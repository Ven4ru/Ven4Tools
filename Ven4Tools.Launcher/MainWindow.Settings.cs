using System;
using System.IO;
using System.Windows;
using Ven4Tools.Launcher.Helpers;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        private string? _appliedTheme;
        internal void ApplyLauncherAppearance()
        {
            var (theme, _) = Shared.SharedAppearance.Read();
            if (theme == null || theme == _appliedTheme) return;
            ThemeService.Apply(theme);
            _appliedTheme = theme;
        }

        private void LoadSettings()
        {
            try
            {
                // Правда — в реестре: галка установщика пишет только туда, а файла настроек
                // при первом запуске ещё нет.
                _autostart = GetAutostart();
                if (File.Exists(_settingsPath))
                {
                    var json = File.ReadAllText(_settingsPath);
                    var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<LauncherSettings>(json);
                    if (settings != null)
                    {
                        _minimizeToTray              = settings.MinimizeToTray;
                        _installPath                 = settings.InstallPath ?? "";
                        _clientPath                  = settings.ClientPath  ?? "";
                        _backgroundUpdates           = settings.BackgroundUpdates;
                        _startMinimized              = settings.StartMinimized;
                        _autoUpdateClient            = settings.AutoUpdateClient;
                        // Незнакомое/повреждённое значение enum (например, из битого
                        // settings.json) тихо откатываем на Auto — не роняем запуск.
                        _downloadSource              = Enum.IsDefined(settings.DownloadSource)
                                                        ? settings.DownloadSource
                                                        : DownloadSource.Auto;
                        _lastKnownCdnIp              = settings.LastKnownCdnIp ?? "";
                        CdnService.SeedLastKnownCdnIp(_lastKnownCdnIp);
                        _lastNotifiedLauncherVersion = settings.LastNotifiedLauncherVersion ?? "";
                        _lastNotifiedClientVersion   = settings.LastNotifiedClientVersion   ?? "";
                        _lastNotifiedNotificationId  = settings.LastNotifiedNotificationId  ?? "";
                        _deferUpdatesOnMetered       = settings.DeferUpdatesOnMetered;
                        LauncherFeatureFlags.Seed(settings.LauncherFlagStallDetection);
                    }
                }
            }
            catch (Exception ex)
            {
                // Молча откатиться на значения по умолчанию — значит потерять путь установки,
                // автозапуск и источник загрузки без единого следа. Сообщаем в журнал.
                AddLog($"⚠️ Не удалось прочитать настройки лаунчера, применены значения по умолчанию: {ex.Message}");
            }
        }

        private void SaveSettings() => TrySaveSettings();

        // false — записать не удалось (причина уже в журнале). Нужен переносу клиента:
        // смена указателя на новую папку считается состоявшейся только после того, как
        // она действительно легла на диск.
        private bool TrySaveSettings()
        {
            try
            {
                var settings = new
                {
                    MinimizeToTray              = _minimizeToTray,
                    InstallPath                 = _installPath,
                    ClientPath                  = _clientPath,
                    BackgroundUpdates           = _backgroundUpdates,
                    Autostart                   = _autostart,
                    StartMinimized              = _startMinimized,
                    AutoUpdateClient            = _autoUpdateClient,
                    DownloadSource              = _downloadSource,
                    LastKnownCdnIp              = _lastKnownCdnIp,
                    LastNotifiedLauncherVersion = _lastNotifiedLauncherVersion,
                    LastNotifiedClientVersion   = _lastNotifiedClientVersion,
                    LastNotifiedNotificationId  = _lastNotifiedNotificationId,
                    DeferUpdatesOnMetered       = _deferUpdatesOnMetered,
                    LauncherFlagStallDetection  = (bool?)LauncherFeatureFlags.StallDetectionEnabled
                };
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(settings, Newtonsoft.Json.Formatting.Indented);
                FileHelper.WriteAllTextAtomic(_settingsPath, json);
                return true;
            }
            catch (Exception ex)
            {
                // Иначе выглядит как «настройка не сохраняется» — переключатель встаёт
                // в новое положение, а после перезапуска возвращается к прежнему.
                AddLog($"⚠️ Не удалось сохранить настройки лаунчера: {ex.Message}");
                return false;
            }
        }

        private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsWindow == null || !_settingsWindow.IsLoaded)
            {
                _settingsWindow = new SettingsWindow(
                    this, _backgroundUpdates, _startMinimized, _autostart, _autoUpdateClient, _downloadSource)
                {
                    Owner = this
                };
                _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            }
            _settingsWindow.Show();
            _settingsWindow.Activate();
        }

        // Значения могут поменяться из контекстного меню трея, пока окно настроек
        // открыто — держим его в курсе.
        private void SyncSettingsWindow() =>
            _settingsWindow?.Sync(_backgroundUpdates, _startMinimized, _autostart, _autoUpdateClient, _downloadSource);

        internal void OnBackgroundUpdatesChanged(bool isChecked)
        {
            _backgroundUpdates = isChecked;
            if (_trayItemBgUpdates != null) _trayItemBgUpdates.Checked = _backgroundUpdates;
            if (_backgroundUpdates)
                _updateService?.Start();
            else
                _updateService?.Stop();
            SaveSettings();
        }

        internal void OnStartMinimizedChanged(bool isChecked)
        {
            _startMinimized = isChecked;
            SaveSettings();
        }

        internal void OnAutostartChanged(bool isChecked)
        {
            _autostart = isChecked;
            if (_trayItemAutostart != null) _trayItemAutostart.Checked = _autostart;
            if (!_isUiTestMode)
                SetAutostart(_autostart);
            SaveSettings();
        }

        internal void OnAutoUpdateClientChanged(bool isChecked)
        {
            _autoUpdateClient = isChecked;
            SaveSettings();
        }

        internal void OnDownloadSourceChanged(DownloadSource source)
        {
            _downloadSource = source;
            SaveSettings();
        }

        private static bool GetAutostart()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
                return key?.GetValue("Ven4Tools.Launcher") != null && !IsAutostartDisabledInWindows();
            }
            catch { return false; }
        }

        // Отметка «выключено» из «Автозагрузки» и Диспетчера задач: запись Run есть, но Windows её не запускает.
        private const string StartupApprovedRun =
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        private static bool IsAutostartDisabledInWindows()
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupApprovedRun);
            return key?.GetValue("Ven4Tools.Launcher") is byte[] { Length: > 0 } mark && (mark[0] & 1) != 0;
        }

        private static void SetAutostart(bool enable)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
                if (key == null) return;

                if (enable)
                {
                    string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                    if (string.IsNullOrEmpty(exe)) return; // single-file publish — MainModule может быть null
                    key.SetValue("Ven4Tools.Launcher", $"\"{exe}\"");
                    using var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupApprovedRun, writable: true);
                    approved?.DeleteValue("Ven4Tools.Launcher", throwOnMissingValue: false);
                }
                else
                {
                    key.DeleteValue("Ven4Tools.Launcher", throwOnMissingValue: false);
                }
            }
            catch { /* ветка HKCU\Run всегда доступна текущему пользователю на запись — отказ здесь исключителен и на работу лаунчера не влияет */ }
        }
    }
}
