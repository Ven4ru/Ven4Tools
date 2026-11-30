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
        // ── Экспорт / Импорт ─────────────────────────────────────────────────

        private async Task RunExportAsync()
        {
            if (IsExporting) return;

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title    = Tr("Экспорт списка приложений"), // системное окно — переводчик WPF его не видит
                Filter   = "Winget package list (*.winget)|*.winget|JSON (*.json)|*.json",
                FileName = $"Ven4Tools-export-{DateTime.Now:yyyy-MM-dd}"
            };
            if (dlg.ShowDialog() != true) return;

            IsExporting = true;
            AppLogger.Write($"📤 Экспорт в {System.IO.Path.GetFileName(dlg.FileName)}...");
            try
            {
                var (code, output) = await WingetRunner.RunAsync($"export -o \"{dlg.FileName}\" {WingetArgs.NonInteractiveLine}");
                // Одного File.Exists мало: SaveFileDialog разрешает выбрать уже
                // существующий файл, и при неудаче winget на диске остаётся СТАРЫЙ файл —
                // проверка проходила, и пользователь получал «✅ Экспортировано»
                // на устаревшие данные. Требуем ещё и нулевой код выхода.
                bool ok = code == 0 && System.IO.File.Exists(dlg.FileName);
                AppLogger.Write(ok ? $"✅ Экспортировано → {dlg.FileName}"
                       : $"⚠ winget: {output.Trim().Split('\n').LastOrDefault()}");
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка экспорта: {ex.Message}"); }
            finally { IsExporting = false; }
        }

        private async Task RunImportAsync()
        {
            if (IsImporting || Views.UiGuards.WarnIfOffline()) return;

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = Tr("Импорт списка приложений"),
                Filter = "Winget package list (*.winget)|*.winget|JSON (*.json)|*.json"
            };
            if (dlg.ShowDialog() != true) return;

            var res = MessageBox.Show(
                $"Будет запущена массовая установка всех пакетов из файла:\n\n{dlg.FileName}\n\nПродолжить?",
                "Подтверждение импорта", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;

            // Общий семафор с каталогом/историей/Windows Update — массовый winget import
            // не должен идти параллельно с другой установкой. Ранний выход по IsBusy —
            // до любых UI-мутаций.
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            var rpOutcome = await Views.UiGuards.ConfirmAndCreateRestorePointAsync(
                "Импорт может установить сразу много приложений.\n\nСоздать точку восстановления Windows перед импортом?",
                "Ven4Tools — перед импортом списка");
            if (rpOutcome == Views.RestorePointOutcome.Cancelled) return;

            IsImporting = true;
            bool reload = false;
            AppLogger.Write($"📥 Импорт из {System.IO.Path.GetFileName(dlg.FileName)}...");
            AppLogger.Write("⏳ Это может занять несколько минут...");
            await InstallationService.InstallSemaphore.WaitAsync();
            try
            {
                // Успех определяется кодом выхода, а не поиском подстрок
                // «успешно»/«successfully» в выводе — проект принципиально не передаёт
                // --locale en-US, поэтому winget печатает на языке системы.
                // Срока на весь импорт нет: winget ставит пакеты один за другим, и прерывает его
                // сторож простоя. Общий предел растёт с размером списка.
                var packages = WingetImportFile.Read(dlg.FileName);
                var before = new InstalledAppsService();
                await before.RefreshAsync();
                var outcome = await WingetGuardedRun.RunAsync(
                    WingetArgs.Modify("import", "-i", dlg.FileName), AppLogger.Write,
                    WingetImportFile.HardLimit(packages.Count), CancellationToken.None);
                int code = outcome.ExitCode;

                if (outcome.Ok)
                    AppLogger.Write(outcome.Reboot
                        ? "✅ Импорт завершён (для части пакетов требуется перезагрузка)"
                        : "✅ Импорт завершён");
                // code == -1 — синтетический признак «winget вообще не отработал»
                else if (code == -1)
                    AppLogger.Write("⚠ Импорт не выполнен: winget не отработал (причина — в логе выше)");
                else
                    AppLogger.Write($"⚠ Импорт завершён с ошибками: {outcome.Reason}");

                if (code != -1 && before.IsLoaded)
                    await FinishImportAsync(packages.Where(p => !before.MayBeInstalled(p.Id)).ToList());

                // Обновляем список, если winget реально отработал: при частичной неудаче
                // часть пакетов всё равно установлена, и список обязан это отразить.
                reload = code != -1;
                if (reload) InstalledAppsChanges.Bump();
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка импорта: {ex.Message}"); }
            finally
            {
                InstallationService.InstallSemaphore.Release();
                IsImporting = false;
            }
            // После освобождения: список ждёт ответа winget об обновлениях, установкам мешать незачем.
            if (reload) await LoadAppsAsync();
        }

        /// <summary>
        /// Итог импорта по факту: что из новых программ встало, а не вставшее — один повтор по
        /// одной (Windows Installer был занят, установщик не работает от имени администратора).
        /// </summary>
        private static async Task FinishImportAsync(List<WingetImportFile.Package> added)
        {
            int failed = 0;
            bool repeatLogged = false;
            foreach (var package in added)
            {
                bool ok = (await InstalledAppsService.QuerySinglePackageAsync(package.Id)).Installed;
                string reason = "недопустимый идентификатор пакета";
                if (!ok && CommandLineGuard.ValidateId(package.Id) && CommandLineGuard.ValidateId(package.Source))
                {
                    if (!repeatLogged) AppLogger.Write("🔁 Повтор в конце импорта: ставим по одной то, что не встало");
                    repeatLogged = true;
                    var outcome = await WingetGuardedRun.RunPackageAsync(
                        "install", package.Id, package.Id, package.Version is { Length: > 0 } version && CommandLineGuard.ValidateId(version)
                            ? new[] { "--source", package.Source, "--version", version }
                            : new[] { "--source", package.Source }, AppLogger.Write, CancellationToken.None);
                    ok = outcome.Ok;
                    reason = outcome.Reason;
                }
                if (!ok)
                {
                    failed++;
                    AppLogger.Write($"⚠ {package.Id}: {reason}");
                }
                await WingetHistory.RecordAsync(package.Id, package.Id, Models.HistoryEntry.ImportSource, ok, reason);
            }
            AppLogger.Write(failed == 0
                ? $"📥 Импорт: новых программ {added.Count}"
                : $"📥 Импорт: новых программ {added.Count - failed}, не встало {failed}");
        }
    }
}
