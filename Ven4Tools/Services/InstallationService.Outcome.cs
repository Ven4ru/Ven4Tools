using System;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    public partial class InstallationService
    {
        // ── Проверка результата установки по факту ──────────────────────────────

        /// <summary>Снимок состояния «установлено ли приложение» на момент проверки
        /// (используется и как baseline до установки, и как итог после неё).</summary>
        private readonly struct InstalledBaseline
        {
            /// <summary>Есть ли вообще надёжный ID для сверки с winget list.</summary>
            public bool VerificationSupported { get; init; }
            public bool WasInstalled { get; init; }
            public string? RegistryBefore { get; init; }
            public string? Version { get; init; }

            public static readonly InstalledBaseline Unsupported = new() { VerificationSupported = false };
        }

        // Ретраи на «нашли / не нашли» после установки — не мгновенная единичная
        // проверка. Индекс winget (реестр/ARP) может не успеть отразить только что
        // завершившуюся установку сразу же — без паузы это источник ложных
        // Unconfirmed. Задержки нарастающие, суммарно ~1.4 с — не бесконечно, но
        // достаточно для типичной задержки записи в реестр установщиком.
        private static readonly TimeSpan[] VerificationRetryDelays =
            { TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(900) };

        /// <summary>
        /// ID для сверки с winget list — тот же способ (AlternativeId ?? Id), что уже
        /// использует бейдж «установлено» в каталоге (CatalogViewModel). «User.»-префикс —
        /// синтетический ID для приложений без каталожной записи в winget (добавлены
        /// вручную только с ChocoId, см. CatalogViewModel.AddChocoSuggestion) — winget list
        /// никогда не найдёт такой токен, сверка была бы фиктивной, поэтому такие ID
        /// заведомо помечаются как «проверка недоступна» (тот же признак, что уже
        /// использует InstallFromWingetAsync, чтобы вообще не пытаться ставить через winget).
        /// </summary>
        private static bool IsVerifiableId(string outcomeCheckId) =>
            !string.IsNullOrEmpty(outcomeCheckId) && !outcomeCheckId.StartsWith("User.", StringComparison.Ordinal);

        // Сверка идёт по ОДНОМУ идентификатору, поэтому и запрашивается ровно один
        // пакет (InstalledAppsService.QuerySinglePackageAsync → `winget list --id ...`),
        // а не весь список установленного. Раньше и baseline, и каждая итерация ретраев
        // поднимали полный `winget list` — до четырёх полных выгрузок на КАЖДОЕ
        // приложение, причём на строго последовательном критическом пути установки
        // (InstallSemaphore допускает одну установку за раз).
        private static async Task<InstalledBaseline> CaptureInstalledBaselineAsync(string outcomeCheckId, bool custom)
        {
            if (!IsVerifiableId(outcomeCheckId)) return InstalledBaseline.Unsupported;

            var (found, version) = await InstalledAppsService.QuerySinglePackageAsync(outcomeCheckId);
            var registry = !found && !custom ? RegistryInstallProof.Read(outcomeCheckId) : null;
            if (registry is { Length: > 0 }) (found, version) = (true, registry);
            return new InstalledBaseline
            {
                RegistryBefore = registry,
                VerificationSupported = true,
                WasInstalled = found,
                Version = found ? version : null
            };
        }

        private static async Task<InstalledBaseline> VerifyInstalledWithRetryAsync(string outcomeCheckId, CancellationToken token)
        {
            if (!IsVerifiableId(outcomeCheckId)) return InstalledBaseline.Unsupported;

            foreach (var delay in VerificationRetryDelays)
            {
                if (delay > TimeSpan.Zero)
                {
                    try { await Task.Delay(delay, token); }
                    catch (OperationCanceledException)
                    {
                        // Отмена во время до-проверки уже завершившегося установщика не
                        // должна обнулять сам факт того, что процесс уже отработал —
                        // просто прекращаем ретраи с тем, что успели узнать.
                        break;
                    }
                }

                // Каждая итерация — это НОВЫЙ запрос к winget (в том и смысл ретраев:
                // индекс winget мог ещё не отразить установку), но теперь без объекта
                // с кэшем на итерацию: QuerySinglePackageAsync ничего между вызовами
                // не сохраняет и запрашивает ровно один пакет вместо всего списка.
                var (found, version) = await InstalledAppsService.QuerySinglePackageAsync(outcomeCheckId);
                if (found)
                    return new InstalledBaseline
                    {
                        VerificationSupported = true,
                        WasInstalled = true,
                        Version = version
                    };
            }
            return new InstalledBaseline { VerificationSupported = true, WasInstalled = false };
        }

        // ── Общий репорт результата установки: сверка по факту + прогресс + лог ──
        // Единая точка для ВСЕХ путей установки (winget, choco, прямая ссылка,
        // локальный установщик, офлайн-кэш) и для двух терминальных точек неудачи
        // (локальный установщик без фолбэка, цепочка источников исчерпана) — код
        // выхода процесса здесь не финальный вердикт, а только одна из вводных для
        // InstallOutcomeEvaluator наравне со сверкой по факту.
        private async Task<(bool Success, string Message, AppInstallProgress Progress)> ReportInstallOutcomeAsync(
            AppInfo app, AppInstallProgress appProgress, IProgress<AppInstallProgress> progress,
            string outcomeCheckId, InstalledBaseline baseline,
            bool exitCodeSuccess, bool reboot, string source,
            CancellationToken token, string? logDetail = null, string? sourceDetail = null)
        {
            // Единственное место, где строится читаемое название способа установки —
            // InstallFailureReport.MethodLabel (тот же метод показывает способ в блоке
            // «Не установлено» каталога). Раньше вызывающий код передавал свою копию
            // строки сюда отдельным параметром, и капитализация разошлась («прямая
            // ссылка» здесь против «Прямая ссылка» там) — один и тот же способ
            // установки читался по-разному в логе и в панели неудач в одной сессии.
            string sourceLabel = InstallFailureReport.MethodLabel(source);
            if (!string.IsNullOrEmpty(sourceDetail)) sourceLabel += $" ({sourceDetail})";

            if (baseline.VerificationSupported)
            {
                appProgress.Status = "🔍 Проверка результата...";
                appProgress.IsIndeterminate = true;
                progress.Report(appProgress);
            }

            var post = await VerifyInstalledWithRetryAsync(outcomeCheckId, token);

            if (baseline.RegistryBefore != null)
            {
                // Сравниваем версии в одном источнике, даже если winget появился в ходе установки.
                var after = RegistryInstallProof.Read(outcomeCheckId);
                if (after is { Length: > 0 } && (!post.WasInstalled || baseline.WasInstalled) &&
                    (outcomeCheckId == "Yandex.Browser"
                        ? await Task.Run(() => RegistryInstallProof.VerifiedBrowser(after), token)
                        : exitCodeSuccess))
                    post = new InstalledBaseline { VerificationSupported = true, WasInstalled = true, Version = after };
            }

            var outcome = InstallOutcomeEvaluator.Evaluate(new InstallOutcomeContext
            {
                VerificationSupported = baseline.VerificationSupported,
                ExitCodeSuccess = exitCodeSuccess,
                WasInstalledBefore = baseline.WasInstalled,
                VersionBefore = baseline.Version,
                FoundAfter = post.WasInstalled,
                VersionAfter = post.Version
            });

            bool success = outcome switch
            {
                InstallOutcome.ConfirmedFailure => false,
                // Проверка недоступна/не выполнялась — как и раньше, доверяем коду
                // выхода целиком (не регрессия для путей без надёжного ID).
                InstallOutcome.NotYetDetermined => exitCodeSuccess,
                _ => true
            };

            string detailSuffix = string.IsNullOrEmpty(logDetail) ? "" : $" — {logDetail}";
            string status, logLine, message;

            switch (outcome)
            {
                case InstallOutcome.ConfirmedSuccess:
                    status = reboot ? "⚠ Установлено. Требуется перезагрузка." : $"✅ Установлено ({sourceLabel})";
                    logLine = reboot
                        ? $"⚠ {app.DisplayName} — {sourceLabel}: установлено (подтверждено по факту), требуется перезагрузка{detailSuffix}"
                        : $"✅ {app.DisplayName} — {sourceLabel}: установлено (подтверждено по факту){detailSuffix}";
                    message = reboot ? "Установлено (требуется перезагрузка)" : "Установлено";
                    break;

                case InstallOutcome.AlreadyUpToDate:
                    // Не «только что поставили» — версия до и после установки совпадает,
                    // хотя код выхода мог быть успешным (типичный no-op тихого инсталлятора).
                    status = "ℹ️ Уже установлено — версия не изменилась";
                    logLine = $"ℹ️ {app.DisplayName} — {sourceLabel}: уже было установлено, версия «{baseline.Version}» не изменилась{detailSuffix}";
                    message = "Уже установлено (версия не изменилась)";
                    // Установщик вернул ошибку: переустановка или выбранная версия не встала.
                    // Программа стоит, поэтому это не провал, но причину (например, «закройте
                    // программу») раньше видел только журнал — в карточке было голое «уже стоит».
                    if (!exitCodeSuccess && !string.IsNullOrEmpty(logDetail))
                    {
                        status += $" ({logDetail})";
                        message += $": {logDetail}";
                    }
                    break;

                case InstallOutcome.Unconfirmed:
                    // Код выхода успешный, но по факту в системе не нашли даже после
                    // ретраев — честно не пишем «Установлено» без оговорки.
                    status = reboot
                        ? "⚠ Установлено, требуется перезагрузка (не удалось подтвердить финальное состояние до перезагрузки)"
                        : "⚠ Похоже, установлено — не удалось подтвердить";
                    logLine = reboot
                        ? $"⚠ {app.DisplayName} — {sourceLabel}: код выхода успешный, требуется перезагрузка, но по факту в системе не найдено (часть инсталляторов дописывают реестр только после перезагрузки){detailSuffix}"
                        : $"⚠ {app.DisplayName} — {sourceLabel}: код выхода успешный, но по факту в системе не найдено даже после повторных проверок{detailSuffix}";
                    message = reboot ? "Установлено, требуется перезагрузка (не подтверждено)" : "Не удалось подтвердить установку";
                    break;

                case InstallOutcome.ConfirmedFailure:
                    status = "❌ Не установлено";
                    logLine = $"❌ {app.DisplayName} — {sourceLabel}: не установлено (код выхода — ошибка, по факту в системе не найдено){detailSuffix}";
                    // Причина (расшифровка кода winget/choco) идёт и в сообщение: оно
                    // попадает в блок «Не установлено» и в отчёт тихой установки, где
                    // раньше стояло голое «Не установлено» без единой зацепки.
                    message = string.IsNullOrEmpty(logDetail) ? "Не установлено" : $"Не установлено: {logDetail}";
                    InstallFailureService.Append(app.DisplayName, app.Id, source,
                        string.IsNullOrEmpty(logDetail) ? "Код выхода — ошибка" : logDetail);
                    break;

                default: // NotYetDetermined — надёжного ID для сверки нет, доверяем коду выхода как раньше
                    if (exitCodeSuccess)
                    {
                        status = reboot ? "⚠ Установлено. Требуется перезагрузка." : $"✅ Установлено ({sourceLabel})";
                        logLine = reboot
                            ? $"⚠ {app.DisplayName} — {sourceLabel}: установлено, требуется перезагрузка (проверка по факту недоступна){detailSuffix}"
                            : $"✅ {app.DisplayName} — {sourceLabel} (проверка по факту недоступна){detailSuffix}";
                        message = reboot ? "Установлено (требуется перезагрузка)" : "Установлено";
                    }
                    else
                    {
                        status = "❌ Ошибка установки";
                        logLine = $"❌ {app.DisplayName} — {sourceLabel}: код выхода — ошибка (проверка по факту недоступна){detailSuffix}";
                        message = string.IsNullOrEmpty(logDetail) ? "Ошибка установки" : $"Ошибка установки: {logDetail}";
                        InstallFailureService.Append(app.DisplayName, app.Id, source,
                            string.IsNullOrEmpty(logDetail) ? "Код выхода — ошибка" : logDetail);
                    }
                    break;
            }

            appProgress.Status = status;
            appProgress.Outcome = outcome;
            appProgress.RebootRequired = success && reboot;
            appProgress.IsIndeterminate = false;
            if (success)
            {
                appProgress.Percentage = 100;
                InstalledAppsChanges.Bump();
                // Обновили из каталога: «Обзор» не должен считать программу до следующей проверки.
                if (post.Version is { Length: > 0 } now && AvailableUpdates.Find(outcomeCheckId) is { } update
                    && update.Available == now)
                    AvailableUpdates.Forget(outcomeCheckId);
            }
            appProgress.Phase = success ? InstallPhase.Done : InstallPhase.Error;
            progress.Report(appProgress);
            Log(logLine);

            // История/трекер версий — только для тех исходов, где реально что-то
            // изменилось (ConfirmedSuccess) или где иного нет и мы доверяем коду
            // выхода как раньше (NotYetDetermined). AlreadyUpToDate и Unconfirmed
            // намеренно исключены: ни «переустановка» не подтверждена, ни то, что
            // приложение вообще появилось — фиксировать в истории нечего.
            bool trackHistory = outcome == InstallOutcome.ConfirmedSuccess
                || (outcome == InstallOutcome.NotYetDetermined && exitCodeSuccess);
            if (trackHistory && ProfileService.Current.SaveInstallHistory)
                await InstallHistoryService.Instance.TrackAsync(app.Id, app.DisplayName, source, app.CategoryString);
            // Фильтр «Неудачные» в «Истории» был всегда пуст: неудачи туда не писались.
            else if (!success && ProfileService.Current.SaveInstallHistory)
                await InstallHistoryService.Instance.TrackAsync(app.Id, app.DisplayName, source, app.CategoryString, success: false);

            return (success, message, appProgress);
        }
    }
}
