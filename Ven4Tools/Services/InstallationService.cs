using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Helpers;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    public partial class InstallationService : IDisposable
    {
        // Общий семафор установки на всё приложение. Установка запускается из трёх мест
        // (каталог, пины в MainWindow, переустановка из истории) — без единого ограничения
        // можно запустить параллельные msiexec, что вызывает ошибку Windows Installer 1618.
        public static readonly SemaphoreSlim InstallSemaphore = new SemaphoreSlim(1, 1);

        // Используется для явной блокировки кнопок вместо тихого ожидания семафора —
        // и каталогом/историей, и УСТАНОВКОЙ патчей Windows Update, т.к. оба используют
        // общую MSI-подсистему и не должны ставить/удалять параллельно.
        // Фоновое СКАЧИВАНИЕ патчей сюда намеренно не входит: оно msiexec не трогает и
        // живёт на своём семафоре (см. WindowsUpdateService) — иначе многоминутная
        // загрузка блокировала бы установку приложений без причины и с ложным
        // сообщением «дождитесь завершения текущей установки».
        public static bool IsBusy => InstallSemaphore.CurrentCount == 0;

        // Один общий HttpClient на приложение: пересоздание на каждый инстанс
        // приводит к socket exhaustion (рекомендация MS).
        // Без глобального таймаута: HttpClient.Timeout ограничивает всё тело ответа,
        // и загрузки больших установщиков (100+ МБ) обрывались через 30 секунд.
        // Таймаут на получение заголовков задаётся per-request через CancellationTokenSource.
        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders = { { "User-Agent", "Ven4Tools" } }
        };
        private readonly string _logPath;
        private readonly object _logLock = new object();
        private readonly bool _logTreeRedirected;

        // Сколько журналов установки хранить. Каждый запуск установки создаёт свой файл,
        // и без ограничения папка logs росла бесконечно: единственной уборкой была
        // ручная кнопка «Очистить логи». Остальные локальные журналы проекта давно
        // ограничены (app.log — ротация по 1 МБ, история установок и журнал сбоев —
        // по 100 записей), этот оставался единственным без предела.
        private const int MaxInstallLogFiles = 30;

        public InstallationService()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var baseDir = Path.Combine(appData, "Ven4Tools");
            var logsFolder = Path.Combine(baseDir, "logs");

            // Проверяем БАЗОВЫЙ каталог (…\Ven4Tools) раньше, чем что-либо в нём
            // создаём — тот же класс проверки, что уже есть у OfflineService.
            // EnsureCacheNotRedirected для офлайн-кэша. Раньше guard проверял только
            // logsFolder/_logPath: обычный процесс того же пользователя мог подменить
            // САМ БАЗОВЫЙ "Ven4Tools" junction'ом на защищённую цель — "…\Ven4Tools\logs"
            // тогда резолвился бы через junction и НЕ являлся бы reparse point'ом сам по
            // себе, guard такую подмену пропускал. Клиент работает elevated, поэтому
            // подмена базового каталога перенаправила бы elevated Directory.CreateDirectory/
            // File.AppendAllText в произвольное защищённое место.
            _logTreeRedirected = PathHelper.IsReparsePoint(baseDir);
            if (!_logTreeRedirected)
            {
                Directory.CreateDirectory(logsFolder);
                TrimOldInstallLogs(logsFolder);
            }

            _logPath = Path.Combine(logsFolder, $"install_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        }

        /// <summary>
        /// Удаляет самые старые журналы установки, оставляя не более
        /// <see cref="MaxInstallLogFiles"/> последних. Порядок — по имени файла:
        /// оно начинается с отсортированной метки времени, поэтому лексикографическая
        /// сортировка совпадает с хронологической и не зависит от времени файловой
        /// системы (его меняет копирование папки). Best-effort: сбой уборки не должен
        /// мешать установке.
        /// </summary>
        private static void TrimOldInstallLogs(string logsFolder)
        {
            try
            {
                // Подменённый ссылкой каталог не трогаем — тот же guard, что у Log()
                // и AppLogger: клиент работает elevated, а папка доступна на запись
                // обычному процессу пользователя.
                if (PathHelper.IsReparsePoint(logsFolder)) return;

                var files = Directory.GetFiles(logsFolder, "install_*.log");
                if (files.Length <= MaxInstallLogFiles) return;

                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length - MaxInstallLogFiles; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
            }
            catch { }
        }

        /// <summary>Сообщение итога, когда набор пропустил уже установленную программу.</summary>
        public const string AlreadyInstalledSkippedMessage = "Уже установлено — пропущено";

        // Диспетчер установки: последовательно пробует стратегии в порядке приоритета
        // (локальный файл → офлайн-кэш → строгий офлайн-abort → цепочка источников
        // winget/choco/direct). Сама логика каждой стратегии вынесена в отдельные
        // приватные методы; поведение идентично прежней монолитной версии.
        public async Task<(bool Success, string Message, AppInstallProgress Progress)> InstallAppAsync(
            AppInfo app, string[] wingetSources, CancellationToken token,
            IProgress<AppInstallProgress> progress, string installDrive, string? version = null,
            Func<string, Task<bool>>? confirmPmInstall = null, bool skipIfInstalled = false)
        {
            // Одна отправка на итог операции, независимо от экрана и числа источников.
            var session = InstallStatistics.Begin(app.IsUserAdded);
            var result = await InstallCoreAsync(app, wingetSources, token, progress, installDrive,
                version, confirmPmInstall, skipIfInstalled);
            if (result.Success && session is { } active)
                InstallStatistics.Submit(active, app.IsUserAdded, result.Message == AlreadyInstalledSkippedMessage,
                    result.Progress.Outcome, app.Id);
            return result;
        }

        private async Task<(bool Success, string Message, AppInstallProgress Progress)> InstallCoreAsync(
            AppInfo app, string[] wingetSources, CancellationToken token,
            IProgress<AppInstallProgress> progress, string installDrive, string? version,
            Func<string, Task<bool>>? confirmPmInstall, bool skipIfInstalled)
        {
            var appProgress = new AppInstallProgress { AppId = app.Id, AppName = app.DisplayName };
            var shortcuts = ProfileService.Current.RemoveNewDesktopShortcuts ? DesktopShortcutCleaner.Take() : null;
            // Окно Windows «Установить драйвер?» — в тихом режиме закрывается, в обычном
            // поднимается на передний план (см. InstallerLockGuard).
            var startedUtc = DateTime.UtcNow;
            using var driverPrompts = InstallerLockGuard.WatchDriverPrompts(startedUtc, App.IsSilentRun, LogToBoth);

            try
            {
                Log($"Начало установки: {app.DisplayName}");
                appProgress.Status = "Начинаем...";
                progress.Report(appProgress);

                token.ThrowIfCancellationRequested();

                // ── Baseline ДО установки: приложение уже стоит? какая версия? ──
                // Опорная точка для сверки по факту после установки (см.
                // InstallOutcomeEvaluator) — без неё нельзя отличить «поставили
                // впервые» от «уже стояло, ничего не изменилось» (AlreadyUpToDate).
                // Тот же ключ (AlternativeId ?? Id), что уже использует
                // CatalogViewModel.UpdateInstalledStatusAsync для бейджа «установлено»
                // на карточках — единая точка правды по всему клиенту.
                // Без AlternativeId (в каталоге нет wingetId: rudesktop, exitlag и т.п.)
                // сверять не с чем: app.Id — внутренний ID каталога, `winget list --id
                // rudesktop` не найдёт его никогда. Раньше такие установки всегда
                // заканчивались «не удалось подтвердить» и не попадали в историю.
                // Пустая строка = «проверка недоступна» (IsVerifiableId) — дальше
                // доверяем коду выхода установщика.
                string outcomeCheckId = app.AlternativeId ?? "";
                var baseline = await CaptureInstalledBaselineAsync(outcomeCheckId, app.IsUserAdded);

                // ── Уже установлено: в наборе не ставим заново ─────────────────
                // Набор (несколько программ или задание из файла ответа) раньше ставил
                // поверх уже установленного (7-Zip на стенде 16.10) — лишние минуты и
                // риск сбросить настройки. Одиночная установка по кнопке и выбранная
                // вручную версия идут как прежде: там переустановка — осознанный выбор.
                if (skipIfInstalled && version == null && baseline.VerificationSupported && baseline.WasInstalled)
                {
                    appProgress.Status = "ℹ️ Уже установлено — пропущено";
                    appProgress.Phase = InstallPhase.Done;
                    appProgress.Outcome = InstallOutcome.AlreadyUpToDate;
                    appProgress.IsIndeterminate = false;
                    appProgress.Percentage = 100;
                    progress.Report(appProgress);
                    Log($"ℹ️ {app.DisplayName}: уже установлено (версия «{baseline.Version}») — пропущено");
                    return (true, AlreadyInstalledSkippedMessage, appProgress);
                }

                // ── Local installer (drag-drop) ────────────────────────────────
                if (!string.IsNullOrEmpty(app.LocalInstallerPath) && File.Exists(app.LocalInstallerPath))
                    return await InstallFromLocalAsync(app, appProgress, progress, installDrive, outcomeCheckId, baseline, token);

                // ── Offline cache ──────────────────────────────────────────────
                // Выбранную версию умеет ставить только winget: в кэше, по прямой ссылке и в
                // Chocolatey лежит последняя, и раньше она ставилась молча вместо выбранной.
                if (version == null)
                {
                    var cacheResult = await InstallFromCacheAsync(app, appProgress, progress, installDrive, outcomeCheckId, baseline, token);
                    if (cacheResult != null) return cacheResult.Value;
                }

                // ── Строгий офлайн без кэша — прекращаем ────────────────────────
                if (OfflineService.IsOffline)
                {
                    appProgress.Status = "❌ Нет в кэше (офлайн режим)";
                    appProgress.Phase = InstallPhase.Error;
                    progress.Report(appProgress);
                    Log($"⚠️ {app.DisplayName}: офлайн режим, установщик не кэширован");
                    return (false, "Офлайн режим — нет кэша", appProgress);
                }

                // ── Цепочка источников (winget/choco/direct) ───────────────────
                return await InstallFromSourcesAsync(
                    app, wingetSources, appProgress, progress, installDrive, version, confirmPmInstall,
                    outcomeCheckId, baseline, token);
            }
            catch (OperationCanceledException)
            {
                appProgress.Status = "⏹️ Отменено";
                appProgress.Phase = InstallPhase.Error;
                appProgress.IsIndeterminate = false;
                progress.Report(appProgress);
                Log($"⏹️ {app.DisplayName} отменено");
                // Отменённая установка не должна оставить за собой занятый Windows Installer.
                await InstallerLockGuard.ReleaseLeftoversAsync(startedUtc, TimeSpan.Zero, LogToBoth);
                throw;
            }
            catch (Exception ex)
            {
                appProgress.Status = "❌ Ошибка";
                appProgress.Phase = InstallPhase.Error;
                appProgress.IsIndeterminate = false;
                progress.Report(appProgress);
                Log($"❌ {app.DisplayName}: {ex.Message}");
                return (false, ex.Message, appProgress);
            }
            finally
            {
                if (shortcuts != null)
                    DesktopShortcutCleaner.RemoveNew(shortcuts, Log);
            }
        }

        /// <summary>
        /// Итог попытки установки из ОДНОГО источника цепочки.
        /// <para><c>Result</c> — терминальный итог: если не null, цепочка источников
        /// на этом заканчивается (источник отработал).</para>
        /// <para><c>FailureDetail</c> — читаемая причина неудачи этого источника
        /// (расшифровка кода выхода), чтобы при исчерпании всей цепочки показать
        /// пользователю не «Код выхода — ошибка», а последнюю внятную причину.</para>
        /// Отдельным полем, а не <c>ref</c>-параметром: C# запрещает <c>ref</c>/<c>out</c>
        /// у async-методов (CS1988).
        /// </summary>
        private readonly struct SourceAttempt
        {
            public (bool Success, string Message, AppInstallProgress Progress)? Result { get; init; }
            public string? FailureDetail { get; init; }

            public static SourceAttempt Finished((bool Success, string Message, AppInstallProgress Progress) result)
                => new() { Result = result };

            public static SourceAttempt Failed(string? failureDetail)
                => new() { FailureDetail = failureDetail };
        }

        // ── Стратегия 3: цепочка источников (winget → choco → direct) ──────────
        private async Task<(bool Success, string Message, AppInstallProgress Progress)> InstallFromSourcesAsync(
            AppInfo app, string[] wingetSources, AppInstallProgress appProgress,
            IProgress<AppInstallProgress> progress, string installDrive, string? version,
            Func<string, Task<bool>>? confirmPmInstall, string outcomeCheckId, InstalledBaseline baseline,
            CancellationToken token)
        {
            string primaryId = !string.IsNullOrEmpty(app.AlternativeId) ? app.AlternativeId : app.Id;

            // ID может приходить из ручного ввода (пользовательские приложения,
            // альтернативные источники) — проверяем всегда перед подстановкой в
            // командную строку winget/choco, чтобы исключить внедрение аргументов.
            if (!CommandLineGuard.ValidateId(primaryId))
            {
                appProgress.Status = "❌ Недопустимый идентификатор пакета";
                appProgress.Phase = InstallPhase.Error;
                appProgress.IsIndeterminate = false;
                progress.Report(appProgress);
                Log($"❌ {app.DisplayName}: недопустимый ID «{primaryId}» — установка отменена");
                InstallFailureService.Append(app.DisplayName, app.Id, "validation", $"Недопустимый ID «{primaryId}»");
                return (false, "Недопустимый идентификатор пакета", appProgress);
            }

            var sourceOrder  = SourceOrderService.GetOrderForCategory(app.CategoryString);
            Log($"🔀 Порядок источников для «{app.DisplayName}»: {string.Join(" → ", sourceOrder)}");

            // Причина неудачи по каждому пройденному источнику — попадёт в блок
            // «Не установлено» и в журнал неудач вместо голого «Код выхода — ошибка».
            var failures = new SourceFailureSummary();

            foreach (var srcId in sourceOrder)
            {
                token.ThrowIfCancellationRequested();

                if (version != null && srcId != SourceOrderSettings.Winget)
                {
                    Log($"⏭ {app.DisplayName}: выбрана версия {version}, этот источник ставит только последнюю — пропущен");
                    failures.Record(srcId, "ставит только последнюю версию");
                    continue;
                }

                // Занятый Windows Installer (чужая установка или остатки прошлой) раньше
                // сразу давал 1618 — теперь сначала ждём его освобождения.
                bool msiWasFree = await InstallerLockGuard.WaitForMsiFreeAsync(LogToBoth, token);
                var sourceStartedUtc = DateTime.UtcNow;

                var attempt = srcId switch
                {
                    SourceOrderSettings.Winget => await InstallFromWingetAsync(
                        app, primaryId, wingetSources, appProgress, progress, installDrive, version,
                        outcomeCheckId, baseline, token),
                    SourceOrderSettings.Choco => await InstallFromChocoAsync(
                        app, appProgress, progress, confirmPmInstall, outcomeCheckId, baseline, token),
                    SourceOrderSettings.Direct => await InstallFromDirectAttemptAsync(
                        app, primaryId, appProgress, progress, installDrive, outcomeCheckId, baseline, token),
                    _ => default
                };
                failures.Record(srcId, attempt.FailureDetail);
                if (attempt.Result != null) return attempt.Result.Value;

                // Источник не справился (в том числе прерван сторожем или по тайм-ауту):
                // его зависший MSI не должен держать блокировку для следующих программ.
                if (InstallerLockGuard.MayReleaseLeftovers(msiWasFree, attempt.FailureDetail))
                    await InstallerLockGuard.ReleaseLeftoversAsync(sourceStartedUtc, InstallerLockGuard.LeftoverGrace, LogToBoth);
            }

            // Все источники исчерпаны — терминальная неудача цепочки. Сверяем с
            // фактическим состоянием системы на случай, если один из источников
            // (например choco) на самом деле справился, но был ошибочно распознан
            // как неудача (см. ReportInstallOutcomeAsync — честная коррекция).
            string finalDetail = failures.Build();
            return await ReportInstallOutcomeAsync(app, appProgress, progress, outcomeCheckId, baseline,
                false, false, "all-sources", token, finalDetail);
        }

        // ── Общий запуск elevated-установщика ──────────────────────────────────
        // Стартует процесс с Verb=runas, ждёт завершения (убивая всё дерево при отмене)
        // и интерпретирует код выхода. Возвращает null, если процесс не запустился;
        // иначе Ok (0 или 3010) и Reboot (3010 = требуется перезагрузка) плюс код выхода.
        //
        // internal, а не private: отмену установки нельзя проверить иначе как реальным
        // процессом, а тест живёт в Ven4Tools.Tests (см. InternalsVisibleTo).
        internal static async Task<(bool Ok, bool Reboot, int ExitCode)?> RunElevatedInstallerAsync(
            ProcessStartInfo psi, CancellationToken token, Action<int>? onStarted = null)
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            onStarted?.Invoke(proc.Id);

            // Скрытое окно — тихая установка: если установщик не понял ключей и ждёт ответа
            // в невидимом окне, раньше ожидание было бесконечным, а общая блокировка
            // установки — занятой навсегда (набор и тихий режим вставали без выхода).
            // Теперь его ведёт тот же сторож простоя, что winget. Видимый мастер
            // (без ключей тихой установки) ждёт человека — его не прерываем.
            if (psi.WindowStyle == ProcessWindowStyle.Hidden)
            {
                string? stalled = await WaitForWingetAsync(proc, token);
                if (stalled != null)
                {
                    AppLogger.Write($"⏱️ Установщик {Path.GetFileName(psi.FileName)} прерван: {stalled}");
                    return (false, false, WingetErrorMapper.StalledByClient);
                }
            }
            else
                await WaitForExitRespectingCancellationAsync(proc, token);

            // 3010 = ERROR_SUCCESS_REBOOT_REQUIRED, 1641 = ERROR_SUCCESS_REBOOT_INITIATED —
            // оба успешные (см. MsiExitCodes). Без 1641 прямая загрузка считала такой
            // исход провалом и скачивала/запускала установщик со следующего зеркала
            // прямо во время уже начатой перезагрузки.
            bool reboot = proc.ExitCode == 3010 || proc.ExitCode == 1641;
            return (proc.ExitCode == 0 || reboot, reboot, proc.ExitCode);
        }

        // Единая точка ожидания процесса с обработкой отмены — вынесена из
        // RunElevatedInstallerAsync, чтобы фикс 452a9f0 не пришлось повторять
        // копипастом в каждом месте, которое ждёт свой процесс (см. RunWingetAsync
        // в InstallationService.Winget.cs — до выноса там жила точно та же ошибка).
        //
        // Пауза намеренно НЕ передаёт token в Task.Delay. Если токен передать —
        // отмена, пришедшая во время паузы (а это практически всё время ожидания:
        // проверка вверху цикла занимает микросекунды, пауза — 100 мс), выбрасывает
        // OperationCanceledException прямо из Task.Delay, минуя ветку Kill. Ветка Kill
        // оказывается фактически недостижимой: `using` у вызывающего освобождает лишь
        // обёртку Process, а сам установщик (msiexec/winget и его дерево) продолжает
        // работу уже после того, как интерфейс отчитался «Отменено».
        internal static async Task WaitForExitRespectingCancellationAsync(Process proc, CancellationToken token)
        {
            while (!proc.HasExited)
            {
                if (token.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    token.ThrowIfCancellationRequested();
                }
                await Task.Delay(100, CancellationToken.None);
            }
        }

        // ── Помощники для выбора диска установки ───────────────────────────────

        private static string GetSystemDriveRoot()
            => Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        /// <summary>
        /// true, если пользователь выбрал диск, отличный от системного.
        /// Только в этом случае имеет смысл переопределять путь установки —
        /// для системного диска поведение по умолчанию и так корректно.
        /// </summary>
        private static bool IsNonSystemDrive(string? installDrive)
        {
            if (string.IsNullOrWhiteSpace(installDrive)) return false;
            string sys = GetSystemDriveRoot().TrimEnd('\\', '/').ToUpperInvariant();
            string sel = installDrive.TrimEnd('\\', '/').ToUpperInvariant();
            return sel.Length >= 2 && sel != sys;
        }

        /// <summary>Базовая папка «{диск}:\Program Files».</summary>
        private static string ProgramFilesOn(string installDrive)
        {
            string root = installDrive.TrimEnd('\\', '/');
            return $"{root}\\Program Files";
        }

        /// <summary>Целевая папка установки для конкретного приложения (best-effort).</summary>
        private static string TargetFolderFor(string installDrive, string appName)
        {
            // Замена недопустимых символов (не удаление) — иначе два разных
            // названия приложений могут схлопнуться в одну и ту же папку
            // (например "A/B" и "AB" раньше давали одинаковый результат "AB").
            string safe = PathHelper.SanitizeFileNameComponent(appName ?? "App");
            if (string.IsNullOrWhiteSpace(safe)) safe = "App";
            return Path.Combine(ProgramFilesOn(installDrive), safe);
        }

        /// <summary>
        /// Best-effort аргумент пути установки для прямых установщиков.
        /// Применяется только при выборе несистемного диска, чтобы не ломать
        /// штатные тихие установки на системный диск.
        /// </summary>
        private static string BuildInstallerLocationArg(bool isMsi, string? installDrive, string appName)
        {
            if (!IsNonSystemDrive(installDrive)) return "";
            if (!isMsi) return ""; // формат EXE-установщика неизвестен — не вмешиваемся
            string target = TargetFolderFor(installDrive!, appName);
            return $" INSTALLDIR=\"{target}\"";
        }

        private void Log(string message)
        {
            try
            {
                lock (_logLock)
                {
                    // Тот же guard, что у AppLogger: журнал установки лежит в том же
                    // доступном пользователю дереве %LocalAppData%\Ven4Tools, а клиент
                    // работает elevated — без проверки подмена каталога/файла junction'ом
                    // перенаправила бы elevated-дозапись в защищённую цель. _logTreeRedirected
                    // покрывает подмену БАЗОВОГО "Ven4Tools" (см. конструктор) — без неё
                    // проверялись только logsFolder/_logPath, а не их общий родитель.
                    if (_logTreeRedirected ||
                        PathHelper.IsReparsePoint(Path.GetDirectoryName(_logPath)!) ||
                        PathHelper.IsReparsePoint(_logPath))
                        return;

                    // Время — ВСЕГДА UTC, а не местное. Хвост именно этого журнала
                    // подставляется в тело issue кнопкой «Сообщить о проблеме»
                    // (AboutViewModel.OpenReportIssue), а issue уходит в публичный
                    // репозиторий: местное время выдаёт часовой пояс пользователя, то
                    // есть грубую геолокацию. Лаунчер свои отчёты перевёл на UTC ещё
                    // раньше (CrashReportWindow/InstallReportWindow), клиент отставал.
                    // Суффикс Z оставлен явно, чтобы читающий свой лог не принял UTC
                    // за местное время.
                    File.AppendAllText(_logPath, $"{DateTime.UtcNow:HH:mm:ss}Z - {message}\n");
                }
            }
            catch { }
        }

        /// <summary>Строка и в журнал установки, и в общий журнал клиента (app.log).</summary>
        private void LogToBoth(string message)
        {
            Log(message);
            AppLogger.Write(message);
        }

        public void Dispose()
        {
            // HttpClient общий (static) — живёт всё время работы приложения, не освобождается здесь.
        }
    }
}
