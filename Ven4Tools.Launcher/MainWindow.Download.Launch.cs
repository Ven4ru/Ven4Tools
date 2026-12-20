using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        private async void BtnLaunchApp_Click(object sender, RoutedEventArgs e)
        {
            if (_isUiTestMode)
            {
                AddLog("UI test: загрузка или запуск клиента");
                return;
            }

            string clientExe = Path.Combine(_clientPath, LauncherPaths.ClientExeName);
            bool clientInstalled = File.Exists(clientExe);

            // Обновление клиента: только когда он установлен, найдено более новое
            // и есть список версий (нужен URL для скачивания). Список версий может
            // отсутствовать офлайн/при GitHub rate-limit — тогда обновление невозможно,
            // но это не должно мешать запуску уже установленного клиента (ниже).
            if (clientInstalled && _clientUpdateAvailable)
            {
                _selectedVersion ??= _availableVersions.FirstOrDefault(v => v.IsLatest);
                if (_selectedVersion != null)
                {
                    // Слот занимаем ДО записи в журнал: раньше эта ветка вообще не
                    // проверяла занятость и перехватывала источник отмены у идущей
                    // операции (например, у тихого автообновления из трея).
                    using var updateLease = TryBeginOperation(
                        "Обновление клиента", TimeSpan.FromMinutes(30));
                    if (updateLease == null) return;

                    AddLog($"⬆ Обновление клиента до {_selectedVersion.Version}...");
                    await DownloadVersionAsync(_selectedVersion, updateLease.Token);
                    return;
                }
                AddLog("⚠️ Обновление недоступно (нет списка версий) — запускаю установленный клиент");
            }

            // Уже установленный клиент запускаем всегда — независимо от доступности сети
            // и наличия списка версий. Список нужен только для скачивания/обновления.
            if (clientInstalled)
            {
                LaunchExistingClient(clientExe);
                return;
            }

            // Клиента на диске нет — для скачивания нужен список версий.
            if (_selectedVersion == null)
            {
                var latest = _availableVersions.FirstOrDefault(v => v.IsLatest);
                if (latest == null) { AddLog("❌ Нет доступных версий"); return; }
                _selectedVersion = latest;
                UpdateVersionDisplay(latest);
            }

            if (!ConfirmSmartAppControlBeforeInstall()) return;

            // Таймаут аренды страхует от подвисшего (не оборванного) соединения: без него
            // HttpClient с Timeout=Infinite может ждать байты бесконечно, и кнопка
            // «Отмена» — единственный выход. См. тот же паттерн в LauncherUpdateService.
            using var downloadLease = TryBeginOperation(
                "Загрузка клиента", TimeSpan.FromMinutes(30));
            if (downloadLease == null) return;

            AddLog($"📥 Загрузка клиента {_selectedVersion.Version}...");
            await DownloadVersionAsync(_selectedVersion, downloadLease.Token);
        }

        // Запуск установленного на диске клиента с подключением watchdog-а.
        // Вынесено из BtnLaunchApp_Click, чтобы запускать клиент из нескольких веток
        // (в т.ч. когда список версий недоступен) без дублирования логики.
        private void QuickPage_Click(object sender, RoutedEventArgs e) =>
            OpenClientPage((string)((System.Windows.Controls.Button)sender).Tag);

        internal async void OpenClientPage(string page)
        {
            if (_isUiTestMode) { AddLog("UI test: " + page); return; }
            if (!btnLaunchApp.IsEnabled) return;
            if (page != "start" && !Ven4Tools.Shared.ClientControlChannel.IsPage(page)) return;
            string exe = Path.Combine(_clientPath, LauncherPaths.ClientExeName);
            if (!File.Exists(exe)) { ShowWindow(); CheckExistingClient(); return; }
            using var lease = TryBeginOperation("Открытие клиента", TimeSpan.FromSeconds(15));
            if (lease == null) return;
            try
            {
                if (page == "start") { LaunchExistingClient(exe); return; }
                if (FileVersionInfo.GetVersionInfo(exe).FileMajorPart < 8)
                {
                    ShowWindow();
                    AddLog("Для быстрого перехода нужен Ven4Tools 8. Запускаю установленную версию.");
                    LaunchExistingClient(exe);
                    return;
                }
                if (!await Ven4Tools.Shared.ClientControlChannel.OpenPageAsync(page))
                    LaunchExistingClient(exe, page);
            }
            catch (Exception ex) { AddLog("Не удалось открыть клиент: " + ex.Message); }
        }

        private void LaunchExistingClient(string clientExe, string? page = null)
        {
            AddLog("🚀 Запуск Ven4Tools...");

            var psi = new ProcessStartInfo { FileName = clientExe, UseShellExecute = true };
            if (page != null) { psi.ArgumentList.Add("--page"); psi.ArgumentList.Add(page); }
            try
            {
                // Освобождаем объект предыдущего запуска: EnableRaisingEvents + Exited
                // держат ссылку на Process, без Dispose это утечка
                _clientProcess?.Dispose();
                _clientProcess = null;

                var clientProcess = Process.Start(psi);
                AddLog("✅ Клиент запущен");

                if (clientProcess != null)
                {
                    _clientProcess = clientProcess;
                    _watchdog?.Dispose();
                    var watchdog = new WatchdogService(clientProcess);
                    _watchdog = watchdog;
                    watchdog.ClientFrozen += report => Dispatcher.Invoke(() => ShowCrashReport(report));
                    watchdog.ClientKilledWithoutCrash += report => Dispatcher.Invoke(() => ShowCrashReport(report));
                    clientProcess.EnableRaisingEvents = true;
                    clientProcess.Exited += (_, _) =>
                    {
                        // Сторож именно ЭТОГО процесса, а не текущее значение поля: если
                        // за это время клиент запустили ещё раз, поле уже держит сторожа
                        // нового процесса — раньше его забирали и освобождали здесь, а
                        // ReportKill получал код выхода чужого процесса. Чужой (уже
                        // освобождённый при повторном запуске) сторож не трогаем.
                        var wd = System.Threading.Interlocked.CompareExchange(ref _watchdog, null, watchdog) == watchdog
                            ? watchdog
                            : null;

                        var crashPath = LauncherPaths.CrashReportPath;
                        bool hasFreshCrash = System.IO.File.Exists(crashPath) &&
                            (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(crashPath)).TotalSeconds < 15;

                        // Код 0 — штатное закрытие клиента пользователем, это не «убийство» процесса
                        int exitCode = 0;
                        try { exitCode = clientProcess.ExitCode; } catch { }
                        if (!hasFreshCrash && wd != null && exitCode != 0)
                            wd.ReportKill(exitCode);

                        wd?.Dispose();

                        // Освобождаем объект процесса и очищаем поле,
                        // если за это время не был запущен новый экземпляр
                        if (ReferenceEquals(_clientProcess, clientProcess))
                            _clientProcess = null;
                        clientProcess.Dispose();
                    };
                }
            }
            catch (Exception ex)
            {
                AddLog($"❌ Ошибка запуска: {ex.Message}");
                if (ShowLaunchFailureExplanation(ex, clientExe)) return;
                MessageBox.Show($"Не удалось запустить клиент: {ex.Message}", "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Показ окна отчёта о зависании/принудительном завершении клиента.
        // Тот же гейт, что и у отчётов при старте лаунчера (ShowStartupReports):
        // окно предлагает опубликовать отчёт ПУБЛИЧНЫМ issue на GitHub, а
        // параноидальный режим клиента обещает отправку отчётов блокировать.
        private void ShowCrashReport(CrashReport report)
        {
            if (ClientPrivacySettings.IsParanoidMode())
            {
                AddLog("🔒 Отчёт о сбое клиента не предлагается: включён параноидальный режим");
                return;
            }
            var win = new CrashReportWindow(report) { Owner = this };
            win.ShowDialog();
        }

        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            // Отменяется ровно та операция, которая сейчас держит слот. Раньше кнопка
            // работала по общему полю, которое к этому моменту могла перезаписать другая
            // операция, — и «Отмена» отменяла не то, что видел пользователь.
            if (_operations.CancelCurrent())
                btnCancelDownload.IsEnabled = false;
        }
    }
}
