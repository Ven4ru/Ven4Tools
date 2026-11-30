using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class NetworkViewModel
    {
        // ── Сброс сети ───────────────────────────────────────────────────────

        private async Task RunResetNetworkAsync()
        {
            // Гейт реентерабельности — см. пояснение в RunAllAsync. Здесь он особенно
            // важен: без него повторный клик до отключения кнопки покажет второй диалог
            // подтверждения и может запустить вторую цепочку netsh параллельно.
            if (IsResettingNetwork) return;
            // ipconfig /release оборвёт идущую загрузку установщика.
            if (Views.UiGuards.WarnIfInstallBusy()) return;
            var confirm = MessageBox.Show(
                "Сброс сетевых настроек:\n\n" +
                "• netsh winsock reset\n• netsh int ip reset\n• ipconfig /release\n• ipconfig /renew\n\n" +
                "Вручную заданные IP-адрес, шлюз и DNS будут потеряны, адаптеры вернутся к автоматическим настройкам. " +
                "Прежние настройки сохранятся в файл, его путь будет в журнале.\n\n" +
                "Потребуются права администратора и перезагрузка.\n\nПродолжить?",
                "Сброс сети", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            IsResettingNetwork = true;
            try
            {
                if (await SaveNetworkDumpAsync() is { } dump)
                    AppLogger.Write($"[Сеть] Прежние настройки сохранены: {dump}. Вернуть: netsh -f \"{dump}\"");
                else if (MessageBox.Show(
                             "Не удалось сохранить прежние сетевые настройки. Сбросить сеть без этой записи?",
                             "Сброс сети", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                AppLogger.Write("[Сеть] Запуск сброса сетевых настроек...");
                // Приложение уже работает с правами администратора (перезапуск через UAC
                // в MainWindow), поэтому runas не нужен — запускаем скрыто и перенаправляем
                // вывод команд в лог-панель вместо отдельного окна консоли.
                //
                // Внутри цепочки — полные пути, а не голые «netsh»/«ipconfig»: cmd ищет
                // короткое имя сначала в ТЕКУЩЕМ каталоге и только потом по PATH, то есть
                // netsh.bat, подложенный в каталог запуска клиента, выполнился бы с правами
                // администратора — ровно то, от чего защищает TrustedExecutablePaths
                // (сам cmd.exe уже запускался по полному пути). /s + внешняя пара кавычек:
                // cmd снимает ровно первую и последнюю кавычку и оставляет кавычки у путей.
                string netsh = TrustedExecutablePaths.NetshExe;
                string ipconfig = TrustedExecutablePaths.IpconfigExe;
                var psi = new ProcessStartInfo
                {
                    FileName  = TrustedExecutablePaths.CmdExe,
                    Arguments = $"/s /c \"\"{netsh}\" winsock reset & \"{netsh}\" int ip reset & " +
                                $"\"{ipconfig}\" /release & \"{ipconfig}\" /renew\"",
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                    WindowStyle            = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true
                };
                int exitCode = -1;
                using var p = Process.Start(psi);
                if (p != null)
                {
                    var stdoutTask = p.StandardOutput.ReadToEndAsync();
                    var stderrTask = p.StandardError.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    exitCode = p.ExitCode;

                    foreach (var line in (await stdoutTask).Split('\n'))
                    {
                        var t = line.Trim();
                        if (!string.IsNullOrWhiteSpace(t)) AppLogger.Write($"[Сеть] {t}");
                    }
                    var err = (await stderrTask).Trim();
                    if (!string.IsNullOrWhiteSpace(err)) AppLogger.Write($"[Сеть] ⚠ {err}");
                }

                // Цепочка команд через «&» возвращает код последней, ненулевой код
                // означает, что часть сброса не удалась (нет прав, DHCP и т.п.).
                if (exitCode == 0)
                {
                    AppLogger.Write("[Сеть] Сброс завершён");
                    MessageBox.Show("Перезагрузите компьютер для применения изменений.",
                        "Готово", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    AppLogger.Write($"[Сеть] ⚠ Сброс завершился с кодом {exitCode} — часть команд могла не выполниться");
                    MessageBox.Show(
                        $"Сброс сетевых настроек завершился с ошибкой (код {exitCode}). Часть команд могла не выполниться.\n\n" +
                        "Запустите приложение от имени администратора и попробуйте ещё раз. Подробности — в логах.",
                        "Сброс не завершён", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[Сеть] Ошибка сброса: {ex.Message}");
                MessageBox.Show("Не удалось сбросить сетевые настройки. Запустите приложение от имени администратора и попробуйте ещё раз.",
                    "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            // Оригинал сбрасывает IsEnabled безусловно (без "if (!_busy)") — сброс сети
            // не вызывается из RunAllAsync, так что busy-гонки здесь нет по построению.
            finally { IsResettingNetwork = false; }
        }

        /// <summary>Настройки сети до сброса (netsh dump) — файлом; null — записать не удалось.</summary>
        private static async Task<string?> SaveNetworkDumpAsync()
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools",
                $"network_before_reset_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var psi = new ProcessStartInfo(TrustedExecutablePaths.NetshExe, "dump")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var p = Process.Start(psi);
                if (p == null) return null;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    // Байтами, без перекодировки: netsh читает файл в той же кодировке, в какой пишет.
                    using (var file = File.Create(path))
                        await p.StandardOutput.BaseStream.CopyToAsync(file, timeout.Token);
                    await p.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    AppLogger.Write("[Сеть] netsh dump не завершился за минуту");
                    return null;
                }
                return p.ExitCode == 0 && new FileInfo(path).Length > 0 ? path : null;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[Сеть] Прежние настройки не сохранены: {ex.Message}");
                return null;
            }
        }
    }
}
