using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Shared;

namespace Ven4Tools.Launcher.Services
{
    public class UpdateBackgroundService : IDisposable
    {
        private Timer? _timer;
        // volatile: поле переприсваивается из UI-потока (Start), а читается
        // из ThreadPool-потока таймера — гарантируем видимость актуальной ссылки
        private volatile CancellationTokenSource _cts = new CancellationTokenSource();
        // Защита от параллельного запуска CheckAllAsync: несколько срабатываний таймера
        // могут наложиться друг на друга. Повторный запуск пропускается, не ждёт.
        private readonly SemaphoreSlim _checkGate = new SemaphoreSlim(1, 1);
        private readonly string _launcherVersion;
        private readonly Func<string> _getClientPath;
        private readonly Action<string>? _log;
        private readonly GitHubService _github = new();

        public string LastNotifiedLauncherVersion { get; set; } = "";
        public string LastNotifiedClientVersion { get; set; } = "";
        public string LastNotifiedNotificationId { get; set; } = "";

        // Первый параметр — тип обновления: "launcher" либо "client"
        public event Action<string, UpdateInfo>? UpdateAvailable;
        // Более новая версия клиента по-прежнему не установлена, хотя уведомление о
        // ней уже показывалось (LastNotifiedClientVersion). Нужна автообновлению:
        // см. комментарий в CheckClientAsync.
        public event Action<UpdateInfo>? ClientUpdateStillPending;
        public event Action<int>? WingetUpgradeCountChanged;
        public event Action<Notification>? NotificationAvailable;

        public UpdateBackgroundService(string launcherVersion, Func<string> getClientPath, Action<string>? log = null)
        {
            _launcherVersion = launcherVersion;
            _getClientPath = getClientPath;
            _log = log;
        }

        private void Log(string message)
        {
            // Внешний логгер может использовать Dispatcher, который недоступен
            // при завершении приложения — сбой логирования не должен ронять проверку.
            try { _log?.Invoke(message); } catch { }
            Debug.WriteLine($"[UpdateBackgroundService] {message}");
        }

        public void Start()
        {
            // Сбрасываем токен отмены (мог быть отменён через Stop). Прежний источник
            // здесь НЕ освобождается намеренно: фоновая проверка могла уже прочитать
            // ссылку на него и вот-вот обратится к .Token — Dispose в этот момент дал бы
            // ObjectDisposedException в задаче, которую никто не наблюдает (таймер
            // запускает CheckAllAsync через `_ = ...`). Освобождение отложено до Dispose,
            // где обращение к освобождённому источнику уже обработано явно.
            if (_cts.IsCancellationRequested)
                _cts = new CancellationTokenSource();

            if (_timer == null)
                _timer = new Timer(_ => { _ = CheckAllAsync(); }, null,
                    TimeSpan.FromSeconds(60), TimeSpan.FromHours(3));
            else
                _timer.Change(TimeSpan.FromSeconds(60), TimeSpan.FromHours(3));
        }

        public void Stop()
        {
            _cts.Cancel();
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private async Task CheckAllAsync()
        {
            // Уже идёт проверка (таймер наложился на ручной вызов) — не ждём, выходим.
            bool entered;
            try
            {
                entered = await _checkGate.WaitAsync(0);
            }
            catch (ObjectDisposedException)
            {
                // Срабатывание таймера, уже стоявшее в очереди пула, пришло после Dispose:
                // исключение ушло бы в задачу «_ = CheckAllAsync()», которую никто не ждёт.
                return;
            }
            if (!entered)
            {
                Log("Проверка обновлений уже выполняется — повторный запуск пропущен.");
                return;
            }

            try
            {
                CancellationToken token;
                try
                {
                    token = _cts.Token;
                }
                catch (ObjectDisposedException)
                {
                    // Сервис освобождён, пока проверка ждала семафор — работать не над чем.
                    return;
                }
                if (token.IsCancellationRequested) return;
                try { await CheckLauncherAsync(); }
                catch (Exception ex) { Log($"Ошибка проверки обновления лаунчера: {ex.Message}"); }

                if (token.IsCancellationRequested) return;
                try { await CheckClientAsync(); }
                catch (Exception ex) { Log($"Ошибка проверки обновления клиента: {ex.Message}"); }

                if (token.IsCancellationRequested) return;
                try
                {
                    // Параноидальный режим клиента запрещает фоновый winget — тот же запрет здесь.
                    if (!ClientPrivacySettings.IsParanoidMode())
                    {
                        int count = await CountWingetUpgradesAsync(token);
                        WingetUpgradeCountChanged?.Invoke(count);
                    }
                }
                catch (Exception ex) { Log($"Ошибка подсчёта обновлений winget: {ex.Message}"); }

                if (token.IsCancellationRequested) return;
                // Параноидальный режим клиента: уведомления владельца — единственное
                // фоновое обращение лаунчера, которое ничего не даёт пользователю
                // технически (не проверка версии, не установка), но каждые 3 часа
                // раскрывает его IP серверам проекта. Тот же гейт, что у публикации
                // отчётов (ShowStartupReports/ShowCrashReport), тем же способом —
                // чтением флага из profile.json клиента.
                if (ClientPrivacySettings.IsParanoidMode())
                {
                    Log("Уведомления не запрашиваются: в клиенте включён параноидальный режим.");
                    return;
                }

                try
                {
                    var notif = await NotificationService.GetLatestAsync(Log);
                    if (notif != null && notif.Id != LastNotifiedNotificationId && !string.IsNullOrEmpty(notif.Message))
                    {
                        LastNotifiedNotificationId = notif.Id;
                        NotificationAvailable?.Invoke(notif);
                    }
                }
                catch (Exception ex) { Log($"Ошибка получения уведомлений: {ex.Message}"); }
            }
            finally
            {
                // Dispose может освободить семафор, пока фоновая проверка ещё идёт.
                try { _checkGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task CheckLauncherAsync()
        {
            // Обнаружение обновления лаунчера — через ту же CDN-first логику, что и
            // ручная проверка (LauncherUpdateService.CheckForUpdateAsync): CDN
            // version.json основной, GitHub резерв. Иначе при недоступности GitHub
            // фоновая проверка вообще не узнавала бы о новой версии (GitHub-only была
            // структурно идентичной, но не исправленной дырой).
            var updateSvc = new LauncherUpdateService(_log);
            var info = await updateSvc.CheckForUpdateAsync(_launcherVersion);
            if (info?.HasUpdate != true) return;
            if (info.LatestVersion == LastNotifiedLauncherVersion) return;
            if (_cts.IsCancellationRequested) return;

            LastNotifiedLauncherVersion = info.LatestVersion!;
            UpdateAvailable?.Invoke("launcher", info);
        }

        private async Task CheckClientAsync()
        {
            string clientExe = Path.Combine(_getClientPath(), LauncherPaths.ClientExeName);
            if (!File.Exists(clientExe)) return;

            var versionInfo = FileVersionInfo.GetVersionInfo(clientExe);
            string installedVersion = versionInfo.FileVersion ?? "0.0.0";

            // Последняя версия клиента из двух источников: CDN version.json (работает
            // при недоступности GitHub) и GitHub-релизы (резерв + release notes).
            // Здесь ВСЕГДА сравниваем оба источника и берём max — не то же самое, что
            // ResolveSetupUpdateAsync у лаунчера (тот при любом обновлении с CDN
            // возвращает его сразу, не сверяясь с GitHub, — см. комментарий там про
            // почему это допустимо). Для клиента так безопаснее: список версий и так
            // всегда идёт с GitHub (release notes), поэтому сравнение с CDN бесплатное.
            // Оба пути закрывают одну и ту же дыру (раньше — GitHub-only проверка,
            // молчавшая при недоступности GitHub), просто разной механикой.
            string? latestVersion = null;
            string? downloadUrl = null;
            string? releaseNotes = null;

            try
            {
                using var cdn = new CdnService();
                var cdnInfo = await cdn.GetVersionInfoAsync();
                if (!string.IsNullOrEmpty(cdnInfo?.Client?.Version))
                {
                    latestVersion = cdnInfo.Client.Version;
                    downloadUrl = cdnInfo.Client.ZipUrl;
                }
            }
            catch { /* CDN недоступен — остаётся GitHub */ }

            var versions = await _github.GetAvailableClientVersions();
            var latest = versions.FirstOrDefault(v => v.IsLatest);
            if (latest != null &&
                (latestVersion == null || VersionComparer.IsNewer(latest.Version, latestVersion)))
            {
                // GitHub опережает CDN (лаг CDN) либо CDN недоступен — берём GitHub.
                latestVersion = latest.Version;
                downloadUrl = latest.DownloadUrl;
                releaseNotes = latest.ReleaseNotes;
            }
            else if (latest != null &&
                     string.Equals(latest.Version, latestVersion, StringComparison.OrdinalIgnoreCase))
            {
                // Версии совпали — подтягиваем release notes из GitHub для уведомления.
                releaseNotes = latest.ReleaseNotes;
            }

            if (latestVersion == null) return;
            if (!VersionComparer.IsNewer(latestVersion, installedVersion)) return;
            if (_cts.IsCancellationRequested) return;
            if (latestVersion == LastNotifiedClientVersion)
            {
                // Уведомление по этой версии уже было — повторно его не показываем. Но
                // само обновление могло не состояться: тихое автообновление откладывается,
                // пока клиент запущен или лаунчер занят другой операцией, и обрывается
                // сбоем сети — «до следующего тика». Раньше следующий тик выходил здесь же,
                // а отметка о показанном уведомлении хранится в настройках и переживает
                // перезапуск: отложенное автообновление не наступало никогда.
                ClientUpdateStillPending?.Invoke(new UpdateInfo
                {
                    HasUpdate = true,
                    CurrentVersion = installedVersion,
                    LatestVersion = latestVersion,
                    DownloadUrl = downloadUrl,
                    ReleaseNotes = releaseNotes
                });
                return;
            }

            LastNotifiedClientVersion = latestVersion;
            UpdateAvailable?.Invoke("client", new UpdateInfo
            {
                HasUpdate = true,
                CurrentVersion = installedVersion,
                LatestVersion = latestVersion,
                DownloadUrl = downloadUrl,
                ReleaseNotes = releaseNotes
            });
        }

        // Разбор вывода winget живёт в общем Ven4Tools.Shared.WingetOutputParser
        // (один файл, подключён и в клиент, и в лаунчер) — раньше это были две
        // независимые копии, которые уже разъехались на практике: ужесточение
        // ANSI-шаблона попало только в клиент, а здесь в выводе оставался мусор,
        // строка-разделитель «---» не находилась, CountWingetUpgradesAsync возвращал 0
        // и лаунчер молча показывал «обновлений нет». Сама петля подсчёта строк теперь
        // тоже там же (ParseUpgradeTableRows) — раньше была продублирована и здесь.
        private async Task<int> CountWingetUpgradesAsync(CancellationToken token)
        {
            System.Diagnostics.Process? p = null;
            try
            {
                // Таймаут 60 сек: зависший winget не должен навсегда блокировать
                // фоновую проверку. Отмена через Stop/Dispose тоже прерывает ожидание.
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

                var wingetPath = TrustedExecutablePaths.ResolveWinget();
                if (wingetPath == null) return 0;

                var psi = new System.Diagnostics.ProcessStartInfo(wingetPath,
                    "upgrade --include-unknown --accept-source-agreements --disable-interactivity")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8
                };
                p = System.Diagnostics.Process.Start(psi);
                if (p == null) return 0;
                var errTask = p.StandardError.ReadToEndAsync(timeoutCts.Token);
                string output = await p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                await p.WaitForExitAsync(timeoutCts.Token);
                await errTask;
                // Сам разбор — общий WingetOutputParser.ParseUpgradeTableRows (та же
                // петля, что и в SystemViewModel.AppUpdates/UpdateBackgroundService
                // клиента) — раньше была продублирована здесь отдельной копией цикла.
                return WingetOutputParser.ParseUpgradeTableRows(output).Count;
            }
            catch (OperationCanceledException)
            {
                // Зависший winget завершаем принудительно, иначе он останется висеть.
                try { p?.Kill(entireProcessTree: true); }
                catch (Exception killEx) { Log($"Не удалось завершить winget: {killEx.Message}"); }
                Log("winget upgrade не ответил за 60 секунд — проверка обновлений winget пропущена.");
                return 0;
            }
            catch (System.ComponentModel.Win32Exception win32Ex) when (win32Ex.NativeErrorCode == 5)
            {
                // Свежеустановленный/обновлённый MSIX-пакет winget не сразу становится
                // исполняемым в текущей сессии (ACL и alias выполнения регистрируются
                // при следующем логоне/перезагрузке) — Process.Start падает с Access
                // Denied, хотя файл физически на месте (ResolveWinget его уже нашёл).
                // Не повод пугать логом сырым текстом .NET-исключения — тихо пропускаем
                // эту проверку, следующий тик таймера повторит её сам.
                Log("winget только что установлен/обновлён и ещё не готов к использованию в этой сессии — проверка обновлений отложена.");
                return 0;
            }
            catch (Exception ex)
            {
                Log($"Ошибка запуска winget upgrade: {ex.Message}");
                return 0;
            }
            finally
            {
                p?.Dispose();
            }
        }


        // Повторный Dispose раньше делал _cts.Cancel() на уже освобождённом источнике
        // и бросал ObjectDisposedException — освобождение выполняется ровно один раз.
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _cts.Cancel();
            _timer?.Dispose();
            _checkGate.Dispose();
            // Источник отмены раньше только отменялся, но не освобождался — вместе с ним
            // оставалась висеть и регистрация отмены. Освобождаем последним: к этому
            // моменту таймер уже остановлен, а фоновая проверка, если она ещё идёт,
            // переживает освобождение (см. чтение .Token в CheckAllAsync).
            _cts.Dispose();
        }
    }
}
