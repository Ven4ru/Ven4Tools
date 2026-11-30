using System;
using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class SystemViewModel
    {
        private void LoadSettings()
        {
            SetField(ref _notifyInstallComplete, ProfileService.Current.NotifyInstallComplete, nameof(NotifyInstallComplete));
            SetField(ref _notifyAppUpdates, ProfileService.Current.NotifyAppUpdates, nameof(NotifyAppUpdates));
            SetField(ref _autoUpdateApps, ProfileService.Current.AutoUpdateApps, nameof(AutoUpdateApps));
            SetField(ref _autoUpdateFrequencyTag,
                ProfileService.Current.AutoUpdateFrequency == AutoUpdateService.Daily ? AutoUpdateService.Daily : AutoUpdateService.Weekly,
                nameof(AutoUpdateFrequencyTag));
            SetField(ref _autoUpdateExcludedText,
                string.Join(Environment.NewLine, ProfileService.Current.AutoUpdateExcluded), nameof(AutoUpdateExcludedText));
            OnPropertyChanged(nameof(AutoUpdateStatusText));

            double catalogTimeout = Math.Clamp(AppSettings.CatalogTimeout, 3, 30);
            double checkTimeout   = Math.Clamp(AppSettings.CheckTimeout, 5, 60);
            SetField(ref _catalogTimeoutValue, catalogTimeout, nameof(CatalogTimeoutValue));
            SetField(ref _checkTimeoutValue, checkTimeout, nameof(CheckTimeoutValue));
            CatalogTimeoutText = $"{(int)catalogTimeout} сек";
            CheckTimeoutText   = $"{(int)checkTimeout} сек";

            SetField(ref _silentInstall, ProfileService.Current.SilentInstall, nameof(SilentInstall));
            SetField(ref _removeNewDesktopShortcuts, ProfileService.Current.RemoveNewDesktopShortcuts, nameof(RemoveNewDesktopShortcuts));
            SetField(ref _defaultInstallFolderText, ProfileService.Current.DefaultInstallFolder, nameof(DefaultInstallFolderText));
            DefaultInstallFolderStatusText = "";

            _loadingCatalogMode = true;
            SetField(ref _catalogModeTag, ProfileService.Current.CatalogMode, nameof(CatalogModeTag));
            _loadingCatalogMode = false;

            _loadingWindowsUpdateMode = true;
            // "NotSet" в профиле означает «вкладку обновлений ещё не открывали», и в этом
            // состоянии фоновая проверка не идёт вообще — даже уведомлений нет
            // (WindowsUpdateBackgroundService.CheckOnceAsync выходит сразу). Пункта
            // "NotSet" в списке нет, поэтому просто показать «Только уведомлять» было бы
            // враньём: пользователь увидел бы уже выбранный режим, ничего не менял и
            // остался бы без фоновой проверки, будучи уверенным в обратном. Поэтому
            // значение сводится к реальному режиму и сразу закрепляется в профиле — тем
            // же способом и с тем же консервативным дефолтом, что и при первом открытии
            // вкладки обновлений (WindowsUpdateViewModel.InitializeAsync).
            string wuMode = ProfileService.Current.WindowsUpdateMode;
            if (wuMode != "NotifyOnly" && wuMode != "NotifyAndDownload")
            {
                wuMode = "NotifyOnly";
                ProfileService.Current.WindowsUpdateMode = wuMode;
                ProfileService.Save();
            }
            SetField(ref _windowsUpdateModeTag, wuMode, nameof(WindowsUpdateModeTag));
            _loadingWindowsUpdateMode = false;
        }

        private void SaveSettings()
        {
            AppSettings.Save(
                catalogTimeout: (int)CatalogTimeoutValue,
                checkTimeout:   (int)CheckTimeoutValue);

            ProfileService.Current.NotifyInstallComplete = NotifyInstallComplete;
            ProfileService.Current.NotifyAppUpdates = NotifyAppUpdates;
            ProfileService.Current.AutoUpdateApps = AutoUpdateApps;
            ProfileService.Current.AutoUpdateFrequency = AutoUpdateFrequencyTag;
            ProfileService.Current.AutoUpdateExcluded = AutoUpdateService.ParseExcluded(AutoUpdateExcludedText);
            ProfileService.Save();
            OnPropertyChanged(nameof(AutoUpdateStatusText));
        }

        // ── Автообновление программ ──────────────────────────────────────────────

        private bool _autoUpdateApps;
        public bool AutoUpdateApps
        {
            get => _autoUpdateApps;
            set
            {
                if (_autoUpdateApps == value) return;
                SetField(ref _autoUpdateApps, value);
                SaveSettings();
            }
        }

        private string _autoUpdateFrequencyTag = AutoUpdateService.Weekly;
        /// <summary>"daily" или "weekly" — значение SelectedValue списка «как часто».</summary>
        public string AutoUpdateFrequencyTag
        {
            get => _autoUpdateFrequencyTag;
            set
            {
                if (string.IsNullOrEmpty(value) || _autoUpdateFrequencyTag == value) return;
                SetField(ref _autoUpdateFrequencyTag, value);
                SaveSettings();
            }
        }

        private string _autoUpdateExcludedText = "";
        /// <summary>Исключения: идентификаторы пакетов winget, по одному в строке.</summary>
        public string AutoUpdateExcludedText
        {
            get => _autoUpdateExcludedText;
            set
            {
                if (_autoUpdateExcludedText == value) return;
                SetField(ref _autoUpdateExcludedText, value ?? "");
                SaveSettings();
            }
        }

        /// <summary>Когда автообновление срабатывало в последний раз и сколько программ в исключениях.</summary>
        public string AutoUpdateStatusText
        {
            get
            {
                var profile = ProfileService.Current;
                string last = profile.AutoUpdateLastRunUtc is { } utc
                    ? $"Последний запуск: {utc.ToLocalTime():dd.MM.yyyy HH:mm}."
                    : "Ещё не запускалось.";
                return profile.AutoUpdateExcluded.Count > 0
                    ? $"{last} В исключениях: {profile.AutoUpdateExcluded.Count}."
                    : last;
            }
        }

        // ── Уведомления / таймауты ───────────────────────────────────────────────

        private bool _notifyInstallComplete = true;
        public bool NotifyInstallComplete
        {
            get => _notifyInstallComplete;
            set
            {
                if (_notifyInstallComplete == value) return;
                SetField(ref _notifyInstallComplete, value);
                SaveSettings();
            }
        }

        private bool _notifyAppUpdates = true;
        public bool NotifyAppUpdates
        {
            get => _notifyAppUpdates;
            set
            {
                if (_notifyAppUpdates == value) return;
                SetField(ref _notifyAppUpdates, value);
                SaveSettings();
            }
        }

        private double _catalogTimeoutValue = 10;
        public double CatalogTimeoutValue
        {
            get => _catalogTimeoutValue;
            set
            {
                if (_catalogTimeoutValue == value) return;
                SetField(ref _catalogTimeoutValue, value);
                CatalogTimeoutText = $"{(int)value} сек";
                SaveSettings();
            }
        }

        private string _catalogTimeoutText = "10 сек";
        public string CatalogTimeoutText { get => _catalogTimeoutText; private set => SetField(ref _catalogTimeoutText, value); }

        private double _checkTimeoutValue = 15;
        public double CheckTimeoutValue
        {
            get => _checkTimeoutValue;
            set
            {
                if (_checkTimeoutValue == value) return;
                SetField(ref _checkTimeoutValue, value);
                CheckTimeoutText = $"{(int)value} сек";
                SaveSettings();
            }
        }

        private string _checkTimeoutText = "15 сек";
        public string CheckTimeoutText { get => _checkTimeoutText; private set => SetField(ref _checkTimeoutText, value); }

        // ── Установка приложений ──────────────────────────────────────────────────

        private bool _silentInstall;
        public bool SilentInstall
        {
            get => _silentInstall;
            set
            {
                if (_silentInstall == value) return;
                SetField(ref _silentInstall, value);
                ProfileService.Current.SilentInstall = value;
                ProfileService.Save();
            }
        }

        private bool _removeNewDesktopShortcuts;
        public bool RemoveNewDesktopShortcuts
        {
            get => _removeNewDesktopShortcuts;
            set
            {
                if (_removeNewDesktopShortcuts == value) return;
                SetField(ref _removeNewDesktopShortcuts, value);
                ProfileService.Current.RemoveNewDesktopShortcuts = value;
                ProfileService.Save();
            }
        }

        private string _defaultInstallFolderText = "";
        public string DefaultInstallFolderText
        {
            get => _defaultInstallFolderText;
            set => ApplyDefaultInstallFolder(value);
        }

        private string _defaultInstallFolderStatusText = "";
        public string DefaultInstallFolderStatusText { get => _defaultInstallFolderStatusText; private set => SetField(ref _defaultInstallFolderStatusText, value); }

        private void BrowseDefaultInstallFolder()
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description         = Tr("Выберите папку установки приложений по умолчанию"),
                ShowNewFolderButton = true
            };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            ApplyDefaultInstallFolder(dlg.SelectedPath);
        }

        /// <summary>
        /// Сохраняет папку установки в профиль, предварительно прогоняя её через тот же
        /// CommandLineGuard.ValidateInstallFolder, которым пользуется путь winget. Иначе
        /// значение молча отбрасывалось бы только в момент установки, и пользователь
        /// считал бы, что папка задана. Пустая строка допустима — это штатный сброс
        /// к выбору winget по умолчанию.
        /// </summary>
        private void ApplyDefaultInstallFolder(string? path)
        {
            string value = (path ?? "").Trim();

            if (!CommandLineGuard.ValidateInstallFolder(value))
            {
                // Поле _defaultInstallFolderText не менялось (запись в него — ниже, после
                // проверки), поэтому оно уже равно ProfileService.Current.DefaultInstallFolder —
                // SetField молча отфильтровал бы это как "значение не изменилось" и не поднял
                // бы PropertyChanged, а без него биндинг TextBox.Text не перечитает старое
                // значение обратно, и отклонённый ввод остался бы висеть на экране. Поднимаем
                // уведомление безусловно — сама пара "поле/профиль" не расходится.
                OnPropertyChanged(nameof(DefaultInstallFolderText));
                DefaultInstallFolderStatusText =
                    "⚠ Путь не принят: нужен абсолютный локальный путь без сетевых имён и кавычек. Оставлено прежнее значение.";
                return;
            }

            SetField(ref _defaultInstallFolderText, value, nameof(DefaultInstallFolderText));
            ProfileService.Current.DefaultInstallFolder = value;
            ProfileService.Save();

            DefaultInstallFolderStatusText = value.Length == 0
                ? "Папка не задана — winget выбирает её сам."
                : $"Сохранено: {value}";
        }

        // ── Область каталога ───────────────────────────────────────────────────────

        private string _catalogModeTag = "full";
        public string CatalogModeTag
        {
            get => _catalogModeTag;
            set
            {
                if (_loadingCatalogMode || _catalogModeTag == value) return;
                SetField(ref _catalogModeTag, value);
                ProfileService.Current.CatalogMode = value;
                ProfileService.Save();
            }
        }

        // ── Обновления Windows ─────────────────────────────────────────────────────

        private string _windowsUpdateModeTag = "NotifyOnly";
        /// <summary>
        /// Режим фоновой работы с обновлениями Windows: "NotifyOnly" —
        /// только уведомление о найденных патчах, "NotifyAndDownload" — плюс тихое
        /// скачивание их в фоне, чтобы установка по клику стартовала мгновенно.
        /// Установка в обоих случаях запускается только вручную.
        /// Тот же приём, что у CatalogModeTag выше (гейт _loading* против записи в
        /// профиль при начальной простановке SelectedValue из XAML).
        /// </summary>
        public string WindowsUpdateModeTag
        {
            get => _windowsUpdateModeTag;
            set
            {
                if (_loadingWindowsUpdateMode || _windowsUpdateModeTag == value) return;
                SetField(ref _windowsUpdateModeTag, value);
                ProfileService.Current.WindowsUpdateMode = value;
                ProfileService.Save();
            }
        }

        // ── Скрытые приложения ─────────────────────────────────────────────────────

        private string _hiddenAppsStatusText = "";
        public string HiddenAppsStatusText { get => _hiddenAppsStatusText; private set => SetField(ref _hiddenAppsStatusText, value); }

        private void UnhideAllApps()
        {
            // Отдельный экземпляр AppManager нарочно: он ничего не держит в памяти
            // кроме файлового состояния (apps.json/alternatives.json/hidden.json).
            var appManager = new AppManager();
            int count = appManager.HiddenAppsCount;
            if (count == 0)
            {
                HiddenAppsStatusText = "Скрытых приложений нет.";
                return;
            }

            appManager.UnhideAllApps();
            HiddenAppsStatusText =
                $"Показано: {count}. Чтобы увидеть их в списке — «Обновить каталог» на вкладке «Каталог» или перезапустите клиент.";
            AppLogger.Write($"👁 Показаны скрытые приложения ({count})");
        }

        // ── Перенос настроек (экспорт/импорт) ─────────────────────────────────────

        private string _transferStatusText = "";
        public string TransferStatusText { get => _transferStatusText; private set => SetField(ref _transferStatusText, value); }

        private void ExportSettings()
        {
            try
            {
                var dlg = new SaveFileDialog
                {
                    Title    = Tr("Экспорт настроек Ven4Tools"),
                    Filter   = Tr("Архив настроек Ven4Tools (*.zip)|*.zip"),
                    FileName = Tr($"Ven4Tools-настройки-{DateTime.Now:yyyy-MM-dd}.zip")
                };
                if (dlg.ShowDialog() != true) return;

                var result = ProfileExportService.Export(dlg.FileName);
                TransferStatusText = result.Message;
                AppLogger.Write(result.Success ? $"📤 {result.Message}" : $"❌ {result.Message}");
                if (!result.Success)
                    MessageBox.Show(result.Message, "Экспорт настроек",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка экспорта настроек: {ex.Message}");
                MessageBox.Show($"Не удалось экспортировать настройки: {ex.Message}",
                    "Экспорт настроек", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ImportSettings()
        {
            try
            {
                var dlg = new OpenFileDialog
                {
                    Title  = Tr("Импорт настроек Ven4Tools"),
                    Filter = Tr("Архив настроек Ven4Tools (*.zip)|*.zip|Все файлы (*.*)|*.*")
                };
                if (dlg.ShowDialog() != true) return;

                var confirm = MessageBox.Show(
                    "Текущие локальные настройки (профиль, пресеты, избранное, скрытые программы, пропущенные обновления, параметры приложения) будут перезаписаны данными из архива.\n\nПродолжить?",
                    "Импорт настроек", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;

                // Откуда ставить программы, решает человек: показываем все источники из архива,
                // переносится ровно показанное.
                var sources = ProfileExportService.ReadSources(dlg.FileName);
                foreach (string reason in sources.Rejected)
                    AppLogger.Write($"⚠ Импорт настроек, не перенесено: {reason}");
                bool withSources = sources.Any && MessageBox.Show(
                    "В архиве есть источники установки:\n\n" + string.Join("\n", sources.Describe()) +
                    "\n\nПеренесите их, только если файл ваш. Перенести?",
                    "Импорт настроек", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

                var result = ProfileExportService.Import(dlg.FileName, withSources ? sources : null);
                // Части переводятся по одной: склеенную строку перевод не узнаёт.
                TransferStatusText = Tr(result.Message);
                if (sources.Rejected.Count > 0)
                    TransferStatusText += Environment.NewLine + Tr($"Не перенесено источников: {sources.Rejected.Count}, причины в журнале");
                AppLogger.Write(result.Success ? $"📥 {result.Message}" : $"❌ {result.Message}");

                if (!result.Success)
                {
                    MessageBox.Show(result.Message, "Импорт настроек",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // Обновляем состояние вкладки и оформление по свежим данным сервисов
                LoadSettings();
                LoadOfflineSettings();
                // Поля офлайн-режимов выставлены мимо сеттеров — без этого импортированный
                // «Принудительный офлайн» не скрывал вкладки до перезапуска.
                RefreshTabVisibility?.Invoke();
                UpdateConnectivityStatus();
                LoadSourceOrderUI();
                SetField(ref _minimizeToTray, ProfileService.Current.MinimizeToTray, nameof(MinimizeToTray));
                // Внешний вид — тем же путём, что в конструкторе (поля напрямую, без
                // сеттеров с Save/Apply). Раньше поля оставались от профиля ДО импорта:
                // выпадающие списки показывали старую тему/язык, а попытка вернуть
                // прежнюю тему глохла в сеттере на проверке «значение не изменилось».
                SetField(ref _themeTag, ProfileService.Current.Theme, nameof(ThemeTag));
                SetField(ref _languageTag, ProfileService.Current.Language, nameof(LanguageTag));
                SetField(ref _reduceMotion, ProfileService.Current.ReduceMotion, nameof(ReduceMotion));
                Ven4Tools.Shared.MotionService.Enabled = !ProfileService.Current.ReduceMotion;
                ThemeService.Apply(ProfileService.Current.Theme);
                ThemeApplied?.Invoke();
                // Язык из импортированных настроек становится выбором и для лаунчера;
                // сам интерфейс сменит язык при следующем запуске.
                LocalizationService.Choose(ProfileService.Current.Language);

                MessageBox.Show(
                    TransferStatusText + "\n\n" + Tr("Настройки применены."),
                    "Импорт настроек", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка импорта настроек: {ex.Message}");
                MessageBox.Show($"Не удалось импортировать настройки: {ex.Message}",
                    "Импорт настроек", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
