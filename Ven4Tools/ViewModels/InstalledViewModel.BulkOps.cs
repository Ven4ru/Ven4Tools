using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class InstalledViewModel
    {
        // ── Обновить всё (winget upgrade --all) ─────────────────────────────────

        private async Task RunUpgradeAllAsync()
        {
            if (IsUpgradingAll) return;

            // Общий семафор с каталогом/историей/Windows Update — иначе winget
            // upgrade --all может пойти параллельно с установкой из другой вкладки
            // (конфликт msiexec, ошибка 1618).
            if (Views.UiGuards.WarnIfInstallBusy() || Views.UiGuards.WarnIfOffline()) return;

            var res = MessageBox.Show(
                "Обновить все приложения через winget?\n\nПропущенные (🔕) и исключённые из автообновления не обновляются. Это может занять продолжительное время.",
                "Обновить всё", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            // Массовое обновление — как и остальные массовые операции вкладки
            // (обновление выбранных/групповое удаление/импорт) предлагаем точку восстановления.
            var rpOutcome = await Views.UiGuards.ConfirmAndCreateRestorePointAsync(
                "Будут обновлены все приложения через winget.\n\nСоздать точку восстановления Windows перед обновлением?",
                "Ven4Tools — перед обновлением всех приложений");
            if (rpOutcome == Views.RestorePointOutcome.Cancelled) return;

            IsUpgradingAll = true;
            AppLogger.Write("⬆ Обновление всех программ: проверка...");
            try
            {
                // По одной, а не «upgrade --all»: у каждой программы свои защиты и свой итог, и
                // пропущенные с исключёнными можно не трогать.
                if (!await AvailableUpdates.RefreshAsync())
                {
                    AppLogger.Write("⚠ Обновление не начато: winget не ответил, список обновлений не получен");
                    return;
                }
                var excluded = ProfileService.Current.AutoUpdateExcluded;
                var entries = AvailableUpdates.Entries;
                var targets = entries
                    .Where(e => !excluded.Any(id => AvailableUpdates.SameId(e.WingetId, id)))
                    .Select(e => (RowFor(e), e.WingetId)).ToList();
                if (entries.Count > targets.Count)
                    AppLogger.Write($"⏭ Исключено из автообновления: {entries.Count - targets.Count}");
                if (AvailableUpdates.UnreadableCount > 0)
                    AppLogger.Write($"⚠ Не разобрано строк winget: {AvailableUpdates.UnreadableCount} — обновите эти программы отдельно");

                await UpdateManyAsync(targets);
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка обновления: {ex.Message}");
            }
            finally
            {
                InstalledAppsChanges.Bump();
                IsUpgradingAll = false;
                // Обновляем список установленных приложений после завершения
                await LoadAppsAsync();
            }
        }

        /// <summary>Строка списка для найденного обновления; список мог быть ещё не загружен.</summary>
        private InstalledApp RowFor(AvailableUpdates.Entry entry) =>
            _allApps.FirstOrDefault(a => a.HasUpdate && string.Equals(a.WingetId, entry.WingetId, StringComparison.OrdinalIgnoreCase))
            ?? _allApps.FirstOrDefault(a => a.HasUpdate && a.Available == entry.Available && AvailableUpdates.SameId(a.WingetId, entry.WingetId))
            ?? new InstalledApp { Name = entry.Name, WingetId = entry.WingetId, Version = entry.Version, Available = entry.Available };

        /// <summary>
        /// Обновляет по одной; упавшие из-за занятого Windows Installer повторяет один раз в конце.
        /// </summary>
        private async Task UpdateManyAsync(List<(InstalledApp App, string WingetId)> targets)
        {
            int updated = 0, failed = 0;
            var busy = new List<(InstalledApp App, string WingetId)>();
            foreach (var target in targets)
            {
                switch (await UpdateAppAsync(target.App, target.WingetId, deferBusy: true))
                {
                    case UpdateResult.Updated: updated++; break;
                    case UpdateResult.Deferred: busy.Add(target); break;
                    default: failed++; break;
                }
            }
            if (busy.Count > 0)
            {
                AppLogger.Write($"🔁 Повтор в конце обновления: {busy.Count} (Windows Installer был занят)");
                foreach (var target in busy)
                {
                    if (await UpdateAppAsync(target.App, target.WingetId) == UpdateResult.Updated) updated++;
                    else failed++;
                }
            }
            AppLogger.Write(failed == 0
                ? $"✅ Обновление завершено: {updated}"
                : $"⚠ Обновление завершено: {updated}, не удалось: {failed}");
        }

        private enum UpdateResult { Updated, Failed, Deferred }

        private async Task RunUpdateSelectedAsync()
        {
            if (IsUpdatingSelected) return;
            try
            {
                if (Views.UiGuards.WarnIfInstallBusy() || Views.UiGuards.WarnIfOffline()) return;

                var visible = DisplayedApps.Where(a => a.IsSelected && a.HasUpdate).ToList();
                if (visible.Count == 0) return;

                if (visible.Count >= 2)
                {
                    var rpOutcome = await Views.UiGuards.ConfirmAndCreateRestorePointAsync(
                        $"Будет обновлено приложений: {visible.Count}.\n\nСоздать точку восстановления Windows перед обновлением?",
                        "Ven4Tools — перед массовым обновлением");
                    if (rpOutcome == Views.RestorePointOutcome.Cancelled) return;
                }

                IsUpdatingSelected = true;
                await UpdateManyAsync(visible.Select(a => (a, a.WingetId)).ToList());
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка: {ex.Message}"); }
            finally { IsUpdatingSelected = false; }
        }

        private async Task RunUpdateAppAsync(InstalledApp? app)
        {
            try
            {
                if (app == null) return;
                if (Views.UiGuards.WarnIfInstallBusy() || Views.UiGuards.WarnIfOffline()) return;
                await UpdateAppAsync(app, app.WingetId);
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка: {ex.Message}"); }
        }

        private async Task RunUninstallAppAsync(InstalledApp? app)
        {
            try
            {
                if (app == null) return;
                if (Views.UiGuards.WarnIfInstallBusy()) return;

                var res = MessageBox.Show(
                    $"Удалить «{app.Name}»?",
                    "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (res != MessageBoxResult.Yes) return;

                await UninstallAppAsync(app);
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка: {ex.Message}"); }
        }

        // ── Операции winget ────────────────────────────────────────────────────

        private async Task<UpdateResult> UpdateAppAsync(InstalledApp app, string wingetId, bool deferBusy = false)
        {
            app.IsProcessing = true;
            AppLogger.Write($"⬆ Обновление {app.Name}...");
            // Общий семафор с каталогом/историей/Windows Update — исключает параллельный
            // msiexec (ошибка 1618) при обновлении одновременно с установкой из другой вкладки.
            await InstallationService.InstallSemaphore.WaitAsync();
            try
            {
                // winget list обрезает длинный ID многоточием — узнаём полный.
                string? id = await AvailableUpdates.ResolveFullIdAsync(wingetId);
                if (id == null)
                {
                    AppLogger.Write($"⚠ {app.Name}: ID приложения усечён winget — обновление недоступно");
                    return UpdateResult.Failed;
                }

                // --include-unknown — как у списка обновлений и «Обновить всё»: иначе программу с
                // неопределяемой версией список показывает, а поштучная команда отвергает.
                var outcome = await WingetGuardedRun.RunPackageAsync(
                    "upgrade", id, app.Name, new[] { "--include-unknown" }, AppLogger.Write, CancellationToken.None);
                if (outcome.MsiBusy && deferBusy)
                {
                    AppLogger.Write($"⏳ {app.Name}: {outcome.Reason}");
                    return UpdateResult.Deferred;
                }
                await WingetHistory.RecordAsync(id, app.Name, Models.HistoryEntry.UpgradeSource, outcome.Ok, outcome.Reason);
                if (!outcome.Ok)
                {
                    AppLogger.Write($"⚠ {app.Name}: {outcome.Reason}");
                    return UpdateResult.Failed;
                }

                InstalledAppsChanges.Bump();
                AvailableUpdates.Forget(id);
                var (found, version) = await InstalledAppsService.QuerySinglePackageAsync(id);
                string newVersion = found && version.Length > 0 ? version : app.Available;
                // Список мог перечитаться, пока шло обновление: правим и его строку.
                foreach (var row in _allApps.Where(a => a.WingetId == app.WingetId && a.Name == app.Name).Append(app).Distinct())
                {
                    row.Version = newVersion;
                    row.Available = "";
                }
                Application.Current?.Dispatcher.Invoke(ApplyFilter);
                AppLogger.Write(outcome.Reboot
                    ? $"✅ {app.Name} обновлён (требуется перезагрузка для завершения)"
                    : $"✅ {app.Name} обновлён");
                return UpdateResult.Updated;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ {app.Name}: {ex.Message}");
                return UpdateResult.Failed;
            }
            finally
            {
                InstallationService.InstallSemaphore.Release();
                app.IsProcessing = false;
            }
        }

        private async Task UninstallAppAsync(InstalledApp app)
        {
            app.IsProcessing = true;
            AppLogger.Write($"🗑 Удаление {app.Name}...");
            // Общий семафор — см. комментарий в UpdateAppAsync.
            await InstallationService.InstallSemaphore.WaitAsync();
            try
            {
                var result = await AppUninstallService.UninstallAsync(app.WingetId, app.Name);
                if (result.Ok)
                {
                    // Список мог перечитаться, пока шло удаление (раздел показали снова):
                    // в нём уже другой объект той же программы.
                    _allApps.RemoveAll(a => a.WingetId == app.WingetId && a.Name == app.Name);
                    ApplyFilter();
                    AppLogger.Write($"✅ {app.Name} удалён");
                }
                else
                {
                    AppLogger.Write($"⚠ {app.Name}: не удалено — {result.Reason}");
                }
            }
            catch (Exception ex) { AppLogger.Write($"❌ {app.Name}: {ex.Message}"); }
            finally
            {
                InstallationService.InstallSemaphore.Release();
                app.IsProcessing = false;
            }
        }

        // ── Групповое удаление ────────────────────────────────────────────────

        private async Task RunUninstallSelectedAsync()
        {
            if (IsUninstallingSelected) return;
            try
            {
                if (Views.UiGuards.WarnIfInstallBusy()) return;

                var selected = DisplayedApps.Where(a => a.IsSelected && a.CanAct).ToList();
                if (selected.Count == 0) return;

                string list = string.Join("\n", selected.Take(10).Select(a => $"  • {a.Name}"));
                if (selected.Count > 10) list += $"\n  ... и ещё {selected.Count - 10}";

                var res = MessageBox.Show(
                    $"Удалить {selected.Count} приложений?\n\n{list}",
                    "Подтверждение удаления", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes) return;

                if (selected.Count >= 2)
                {
                    var rpOutcome = await Views.UiGuards.ConfirmAndCreateRestorePointAsync(
                        $"Будет удалено приложений: {selected.Count}.\n\nСоздать точку восстановления Windows перед удалением?",
                        "Ven4Tools — перед групповым удалением");
                    if (rpOutcome == Views.RestorePointOutcome.Cancelled) return;
                }

                IsUninstallingSelected = true;

                foreach (var app in selected)
                    await UninstallAppAsync(app);
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка: {ex.Message}"); }
            finally { IsUninstallingSelected = false; }
        }
    }
}
