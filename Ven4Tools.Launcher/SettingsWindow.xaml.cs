using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    public partial class SettingsWindow : Window
    {
        private readonly MainWindow _owner;

        private async Task RefreshReadinessAsync(string folder)
        {
            Readiness.Text = Tr("Проверяем компоненты…");
            string text;
            try { text = await Task.Run(() => DescribeInstallation(folder)); }
            catch (Exception ex)
            {
                LauncherLog.Write($"[Readiness] {ex.GetType().Name}");
                text = Tr("Не удалось проверить компоненты");
            }
            if (folder == _owner.CurrentClientPath) Readiness.Text = text;
        }

        private static string DescribeInstallation(string folder)
        {
            string os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
            string edition = LauncherEdition.ClientUsesLegacyBuild ? Tr("Для Windows 10 без обновлений") : Tr("Обычная версия");
            string client = Tr("Клиент не найден");
            string winget = Tr("WinGet не найден");
            try
            {
                string exe = System.IO.Path.Combine(folder, LauncherPaths.ClientExeName);
                if (System.IO.File.Exists(exe))
                {
                    client = Tr("Клиент найден");
                    var options = new System.IO.EnumerationOptions
                    {
                        RecurseSubdirectories = true, AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
                        IgnoreInaccessible = false
                    };
                    long bytes = 0;
                    foreach (var file in new System.IO.DirectoryInfo(folder).EnumerateFiles("*", options)) bytes += file.Length;
                    client = Tr($"Размер папки клиента: {bytes / 1048576d:F1} МБ");
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException) { }
            try { if (!string.IsNullOrEmpty(TrustedExecutablePaths.ResolveWinget())) winget = Tr("WinGet доступен"); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return string.Join(Environment.NewLine, os, edition, client, folder, winget);
        }

        private void Manage(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: Button action } || !action.IsEnabled) return;
            Close();
            if (sender == TestClient) _owner.OpenClientPage("start");
            else action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        private void Troubleshoot(object sender, RoutedEventArgs e)
        {
            if (Issue.SelectedIndex == 2)
            {
                if (_owner.btnFindClient.IsEnabled) { Close(); _owner.btnFindClient.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                return;
            }
            Button action = Issue.SelectedIndex == 1 ? btnConnectionDiagnostics : btnCheckIntegrity;
            action.BringIntoView();
            action.Focus();
        }

        // Программная установка значений в Sync поднимает и SelectionChanged у
        // ComboBox, и Checked/Unchecked у флажков-переключателей — глушим обработчики
        // на время синхронизации, чтобы не было каскада Save/обратной записи того же
        // значения. Раньше флажки слушали Click, который программной установкой не
        // поднимается, и глушить было нечего — но вместе с этим не поднимался он и при
        // переключении через средства автоматизации/экранного диктора (UIA-паттерн
        // Toggle вызывает OnToggle, а не Click): галка вставала в новое положение, а
        // настройка молча не сохранялась. Checked/Unchecked покрывают все три способа.
        private bool _suppressSourceChange;
        private bool _suppressToggleChange;
        private bool _suppressLanguageChange;

        private const string LanguageChangeNotice =
            "Язык интерфейса сменится после перезапуска лаунчера и клиента.\n\n" +
            "The interface language will change after you restart the launcher and the client.";

        // Отчёт последней проверки: по нему работает кнопка «Исправить». Хранится
        // именно отчёт, а не флаг «есть что чинить» — починка обязана применять тот
        // самый манифест, который проверка видела и по которому строила список.
        private ClientIntegrityReport? _lastIntegrityReport;

        // Длинный список расхождений полностью в окно настроек не помещается и не
        // должен: подробности всё равно уходят в журнал лаунчера.
        private const int MaxDisplayedFindings = 100;

        public SettingsWindow(MainWindow owner, bool backgroundUpdates, bool startMinimized,
            bool autostart, bool autoUpdateClient, DownloadSource downloadSource)
        {
            InitializeComponent();
            _owner = owner;
            InstallParts.DataContext = owner.btnInstallMissing;
            LocateClient.DataContext = owner.btnFindClient;
            RemoveClient.DataContext = owner.btnDeleteClient;
            TestClient.DataContext = owner.btnLaunchApp;
            var (theme, linked) = Shared.SharedAppearance.Read();
            foreach (ComboBoxItem item in ThemeChoice.Items)
                if ((string)item.Tag == (theme ?? "dark")) ThemeChoice.SelectedItem = item;
            LinkTheme.IsChecked = linked;
            AnimateLauncher.IsChecked = Shared.MotionService.Enabled;
            AnimateLauncher.IsEnabled = Environment.GetEnvironmentVariable("VEN4TOOLS_REDUCE_MOTION") != "1";
            AnimateLauncher.Click += (_, _) =>
            {
                owner.SaveMotion(AnimateLauncher.IsChecked == true);
                AnimateLauncher.IsChecked = Shared.MotionService.Enabled;
            };
            void ChangeAppearance(object sender, RoutedEventArgs e)
            {
                if (ThemeChoice.SelectedItem is not ComboBoxItem item) return;
                if (Shared.SharedAppearance.Save((string)item.Tag, LinkTheme.IsChecked == true))
                    _owner.ApplyLauncherAppearance();
                else MessageBox.Show(Tr("Не удалось сохранить настройки"));
            }
            ThemeChoice.SelectionChanged += ChangeAppearance;
            LinkTheme.Click += ChangeAppearance;
            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 24);
            Sync(backgroundUpdates, startMinimized, autostart, autoUpdateClient, downloadSource);
            InitInstallFolderBlock();
            InitTrustNetworkBlocks();

            _suppressLanguageChange = true;
            cmbLanguage.SelectedValue = LauncherLanguage.Setting;
            _suppressLanguageChange = false;
        }

        // Значения расставляет владелец (в т.ч. из меню трея, пока окно открыто) —
        // обработчики на это время заглушены, иначе Sync тут же записал бы обратно
        // то, что только что прочитал.
        internal void Sync(bool backgroundUpdates, bool startMinimized, bool autostart,
            bool autoUpdateClient, DownloadSource downloadSource)
        {
            _suppressToggleChange = true;
            chkBackgroundUpdates.IsChecked = backgroundUpdates;
            chkStartMinimized.IsChecked    = startMinimized;
            chkAutostart.IsChecked         = autostart;
            rbAutoUpdateManual.IsChecked   = !autoUpdateClient;
            rbAutoUpdateAuto.IsChecked     = autoUpdateClient;
            _suppressToggleChange = false;
            UpdateAutoUpdateNote();

            // Порядок пунктов ComboBox совпадает с порядком членов enum DownloadSource:
            // индекс == (int)значение.
            _suppressSourceChange = true;
            cmbDownloadSource.SelectedIndex = (int)downloadSource;
            _suppressSourceChange = false;
        }

        // «Автоматически» без фоновой проверки не сработает — говорим об этом рядом с переключателем.
        private void UpdateAutoUpdateNote() =>
            txtAutoUpdateNote.Visibility = rbAutoUpdateAuto.IsChecked == true && chkBackgroundUpdates.IsChecked != true
                ? Visibility.Visible : Visibility.Collapsed;

        private void ChkBackgroundUpdates_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressToggleChange) return;
            UpdateAutoUpdateNote();
            _owner.OnBackgroundUpdatesChanged(chkBackgroundUpdates.IsChecked == true);
        }

        private void ChkStartMinimized_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressToggleChange) return;
            _owner.OnStartMinimizedChanged(chkStartMinimized.IsChecked == true);
        }

        private void ChkAutostart_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressToggleChange) return;
            _owner.OnAutostartChanged(chkAutostart.IsChecked == true);
        }

        // Только Checked: в группе переключателей снятие галки со старого варианта и
        // установка на новый — одно действие пользователя, и обрабатывать его дважды
        // (второй раз с ещё не обновлённым состоянием) незачем.
        private void RbAutoUpdateMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressToggleChange) return;
            UpdateAutoUpdateNote();
            _owner.OnAutoUpdateClientChanged(rbAutoUpdateAuto.IsChecked == true);
        }

        private void CmbDownloadSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSourceChange) return;
            if (cmbDownloadSource.SelectedIndex < 0) return;
            _owner.OnDownloadSourceChanged((DownloadSource)cmbDownloadSource.SelectedIndex);
        }

        private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressLanguageChange) return;
            if (cmbLanguage.SelectedValue is not string setting) return;
            // Окна на лету не переводятся: новый язык включается при следующем запуске.
            // Сообщение сразу на двух языках и мимо перевода: его должен понять и тот,
            // кто уходит с языка, и тот, кто на него приходит.
            if (LauncherLanguage.Choose(setting))
                System.Windows.MessageBox.Show(this,
                    LanguageChangeNotice, "Ven4Tools", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>
        /// Открывает проводник с выделенным launcher.log. Именно выделение файла, а не
        /// просто папки: рядом лежат краш-отчёты и журналы установки, и «откройте папку
        /// и найдите нужный файл» — заведомо худшая инструкция, чем готовое выделение.
        /// Если журнал ещё не создан (первый запуск, запись отключена ошибкой диска) —
        /// открываем саму папку.
        /// </summary>
        private void BtnOpenLogFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(LauncherLog.LogDirectory);

                var psi = System.IO.File.Exists(LauncherLog.LogPath)
                    ? new System.Diagnostics.ProcessStartInfo(TrustedExecutablePaths.ExplorerExe, $"/select,\"{LauncherLog.LogPath}\"")
                    : new System.Diagnostics.ProcessStartInfo(TrustedExecutablePaths.ExplorerExe, $"\"{LauncherLog.LogDirectory}\"");
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Не удалось открыть папку журнала:\n{ex.Message}\n\nПуть: {LauncherLog.LogDirectory}",
                    "Журнал лаунчера", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // --- Диагностика клиента ---

        // async void обработчик обязан ловить всё сам: необработанное исключение из
        // него уронило бы весь лаунчер, а не только окно настроек.
        private async void BtnCheckIntegrity_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await RunIntegrityCheckAsync();
            }
            catch (Exception ex)
            {
                ShowIntegrityStatus($"Проверка не выполнена: {ex.Message}", "StatusDanger");
            }
            finally
            {
                btnCheckIntegrity.IsEnabled = true;
            }
        }

        private async void BtnRepairIntegrity_Click(object sender, RoutedEventArgs e)
        {
            var report = _lastIntegrityReport;
            if (report == null) return;

            try
            {
                btnRepairIntegrity.IsEnabled = false;
                btnCheckIntegrity.IsEnabled = false;
                ShowIntegrityStatus("Восстановление...", "StatusInfo");

                bool repaired = await _owner.RepairClientIntegrityAsync(report, CancellationToken.None);
                if (!repaired)
                {
                    ShowIntegrityStatus(
                        $"Не удалось исправить: {report.RepairMessage ?? "подробности в журнале лаунчера"}",
                        "StatusDanger");
                    return;
                }

                // Перепроверяем по факту, а не верим успешному применению: «Исправлено»
                // должно означать «сверено заново и совпало», иначе это обещание.
                await RunIntegrityCheckAsync();
                if (_lastIntegrityReport?.Status == ClientIntegrityStatus.Healthy)
                {
                    ShowIntegrityStatus("✅ Исправлено — целостность клиента подтверждена", "StatusSuccess");
                }
            }
            catch (Exception ex)
            {
                ShowIntegrityStatus($"Восстановление не выполнено: {ex.Message}", "StatusDanger");
            }
            finally
            {
                btnCheckIntegrity.IsEnabled = true;
            }
        }

        private async Task RunIntegrityCheckAsync()
        {
            btnCheckIntegrity.IsEnabled = false;
            ResetIntegrityView();
            ShowIntegrityStatus("Проверка...", "StatusInfo");

            var report = await _owner.CheckClientIntegrityAsync(CancellationToken.None);
            _lastIntegrityReport = report;

            if (report == null)
            {
                // null — проверка не состоялась (уже идёт другая операция, отмена или
                // сбой). Причина уже в журнале, здесь незачем её выдумывать заново.
                ShowIntegrityStatus(
                    "Проверка не завершена — подробности в журнале лаунчера", "StatusWarning");
                return;
            }

            RenderIntegrityReport(report);
        }

        private void RenderIntegrityReport(ClientIntegrityReport report)
        {
            // ACL — независимая находка: показывается при любом исходе сверки файлов,
            // в том числе когда сверить не удалось. Только информирование: менять права
            // папки без отдельного осознанного решения пользователя лаунчер не будет.
            txtIntegrityAcl.Visibility = report.AclCompromised ? Visibility.Visible : Visibility.Collapsed;

            switch (report.Status)
            {
                case ClientIntegrityStatus.NotInstalled:
                    ShowIntegrityStatus("Клиент не установлен — проверять нечего", "StatusWarning");
                    break;

                case ClientIntegrityStatus.ManifestUnavailable:
                    ShowIntegrityStatus(
                        "Не удалось проверить целостность — сервер недоступен, попробуйте позже",
                        "StatusWarning");
                    ShowIntegrityDetail(report.Summary);
                    break;

                case ClientIntegrityStatus.VersionNotCurrent:
                    // Не «сервер недоступен, попробуйте позже»: эталон публикуется
                    // только для текущей версии, и ждать тут нечего — нужно обновиться.
                    ShowIntegrityStatus(
                        report.Headline ?? "Проверка доступна только для текущей версии клиента",
                        "StatusWarning");
                    ShowIntegrityDetail(report.Detail ?? report.Summary);
                    break;

                case ClientIntegrityStatus.CheckFailed:
                    ShowIntegrityStatus("Не удалось прочитать файлы клиента", "StatusDanger");
                    ShowIntegrityDetail(report.Summary);
                    break;

                case ClientIntegrityStatus.ExecutableCorrupted:
                    ShowIntegrityStatus(
                        "Клиент повреждён — переустановите его полностью через обычное обновление",
                        "StatusDanger");
                    ShowIntegrityDetail(report.Summary);
                    break;

                case ClientIntegrityStatus.FullReinstallRecommended:
                    ShowIntegrityStatus(
                        "Слишком много расхождений с опубликованной версией — переустановите клиент " +
                        "полностью через обычное обновление",
                        "StatusDanger");
                    // Доля совпавших файлов и проценты — внутри причины плана.
                    ShowIntegrityDetail(report.Plan?.Reason ?? report.Summary);
                    break;

                case ClientIntegrityStatus.Healthy:
                    ShowIntegrityStatus("✅ Целостность клиента подтверждена, ошибок не найдено", "StatusSuccess");
                    ShowIntegrityDetail(report.Summary);
                    break;

                case ClientIntegrityStatus.RepairAvailable:
                    ShowIntegrityStatus("Найдены расхождения с опубликованной версией", "StatusWarning");
                    ShowIntegrityDetail(report.Summary);
                    ShowFindings(report);
                    btnRepairIntegrity.IsEnabled = true;
                    btnRepairIntegrity.Visibility = Visibility.Visible;
                    break;
            }
        }

        private void ShowFindings(ClientIntegrityReport report)
        {
            if (report.Plan == null) return;

            var lines = new List<string>();
            foreach (var entry in report.Plan.ToDownload)
            {
                lines.Add($"⟳ {entry.Path} — повреждён или отсутствует");
            }
            foreach (string path in report.Plan.ToDelete)
            {
                lines.Add($"✖ {path} — лишний файл, будет удалён");
            }

            int total = lines.Count;
            if (total > MaxDisplayedFindings)
            {
                lines.RemoveRange(MaxDisplayedFindings, total - MaxDisplayedFindings);
                lines.Add($"…и ещё {total - MaxDisplayedFindings}");
            }

            lstIntegrityFindings.ItemsSource = lines;
            pnlIntegrityFindings.Visibility = Visibility.Visible;
        }

        private void ResetIntegrityView()
        {
            txtIntegrityDetail.Visibility = Visibility.Collapsed;
            txtIntegrityAcl.Visibility = Visibility.Collapsed;
            pnlIntegrityFindings.Visibility = Visibility.Collapsed;
            lstIntegrityFindings.ItemsSource = null;
            btnRepairIntegrity.Visibility = Visibility.Collapsed;
            _lastIntegrityReport = null;
        }

        private void ShowIntegrityStatus(string text, string brushKey)
        {
            txtIntegrityStatus.Text = text;
            txtIntegrityStatus.Foreground = (Brush)FindResource(brushKey);
            txtIntegrityStatus.Visibility = Visibility.Visible;
        }

        private void ShowIntegrityDetail(string text)
        {
            txtIntegrityDetail.Text = text;
            txtIntegrityDetail.Visibility = Visibility.Visible;
        }
    }
}
