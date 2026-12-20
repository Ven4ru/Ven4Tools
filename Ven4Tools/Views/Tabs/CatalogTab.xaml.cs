using System;
using System.Windows;
using System.Windows.Controls;
using Ven4Tools.Models;
using Ven4Tools.Services;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Views.Tabs
{
    // Тонкая обёртка над CatalogViewModel — вся логика (загрузка каталога, поиск,
    // доступность, установка, пресеты) перенесена в Ven4Tools/ViewModels при
    // переходе на MVVM (2026-07-13, см. audit по добавлению Play-кнопки).
    // Публичный контракт (события/методы/свойства ниже) сохранён без изменений —
    // MainWindow.xaml.cs обращается к ним напрямую.
    public partial class CatalogTab : UserControl
    {
        private readonly CatalogViewModel _viewModel = new();
        private bool _initialized;
        private bool _eventsSubscribed;
        private bool _settingsSubscribed;
        // Профиль меняли, пока вкладка была выгружена, — фильтры применяются при возврате.
        private bool _profileDirty;
        private int _lastSourceOrderVersion = SourceOrderService.Version;
        private Action? _profileChangedHandler;
        private bool _availabilityShutdownHooked;

        public event Action? SwitchToUpdatesRequested
        {
            add => _viewModel.SwitchToUpdatesRequested += value;
            remove => _viewModel.SwitchToUpdatesRequested -= value;
        }

        public bool IsInstalling => _viewModel.IsInstalling;
        public string SelectedInstallDrive => _viewModel.SelectedInstallDrive;

        private readonly Button _scenario = new()
        {
            Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(12, 4, 0, 4), Padding = new Thickness(14, 6, 14, 6),
            ToolTip = "Открыть параметры Windows. Изменения вы выбираете самостоятельно."
        };

        internal void ShowScenario(string key)
        {
            var (label, page) = key switch
            {
                "home" => ("Выбрать приложения по умолчанию", "defaultapps"),
                "games" => ("Настроить игровой режим", "gaming-gamemode"),
                "work" => ("Настроить уведомления", "notifications"),
                "family" => ("Настроить размер текста", "easeofaccess-display"),
                "dev" => ("Параметры для разработчиков", "developers"),
                "laptop" => ("Настроить питание и сон", "powersleep"),
                _ => ("", "")
            };
            _scenario.Content = label;
            _scenario.Visibility = page.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _scenario.Click -= OpenSettings;
            _scenario.Tag = page;
            _scenario.Click += OpenSettings;
        }

        private void OpenSettings(object sender, RoutedEventArgs e)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:" + _scenario.Tag) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }

        public CatalogTab()
        {
            InitializeComponent();
            DataContext = _viewModel;
            _viewModel.OwnerWindowProvider = () => Window.GetWindow(this);
            var panel = new DockPanel();
            DockPanel.SetDock(_scenario, Dock.Top);
            panel.Children.Add(_scenario);
            panel.Children.Add(new CatalogCardsView(_viewModel.CategoryHeaders));
            Content = panel;

            _profileChangedHandler = () => Dispatcher.Invoke(() =>
            {
                if (IsLoaded) _viewModel.ApplyProfileFilters();
                else _profileDirty = true;
            });

            Loaded += (_, _) => TabInitGuard.RunSync(OnTabLoaded,
                "CatalogTab.OnTabLoaded");
            Unloaded += (_, _) =>
            {
                if (_eventsSubscribed)
                {
                    SourceOrderService.Changed -= _viewModel.OnSourceOrderChanged;
                    _eventsSubscribed = false;
                }
            };
        }

        private void OnTabLoaded()
        {
            // Loaded может срабатывать многократно (переключение вкладок) —
            // подписываемся только один раз, иначе обработчики дублируются.
            if (!_eventsSubscribed)
            {
                SourceOrderService.Changed += _viewModel.OnSourceOrderChanged;
                _eventsSubscribed = true;
            }
            // Профиль и настройки — на весь сеанс (вкладка кэшируется и живёт столько же).
            // Раньше и от них отписывались в Unloaded: вкладки показываются по одной, и
            // смена области каталога или таймаутов в «Настройках» (и «Импорт настроек»)
            // уходила в пустоту — каталог жил по-старому до перезапуска.
            if (!_settingsSubscribed)
            {
                ProfileService.Changed += _profileChangedHandler;
                AppSettings.Changed    += OnAppSettingsChanged;
                _settingsSubscribed = true;
            }
            if (_profileDirty)
            {
                _profileDirty = false;
                _viewModel.ApplyProfileFilters();
            }
            // Отменяем ретраи доступности при закрытии окна (вкладка кэшируется и
            // переиспользуется, поэтому привязываемся к закрытию окна, а не к Unloaded).
            if (!_availabilityShutdownHooked)
            {
                var window = Window.GetWindow(this);
                if (window != null)
                {
                    window.Closed += (_, _) => _viewModel.CancelAvailabilityRetries();
                    _availabilityShutdownHooked = true;
                }
            }
            if (!_initialized)
            {
                _initialized = true;
                TabInitGuard.Run(async () =>
                {
                    await _viewModel.EnsureLoadedAsync();
                    _lastSourceOrderVersion = SourceOrderService.Version;
                }, "CatalogTab.LoadAsync");
            }
            else
            {
                // Ставили или удаляли из другого раздела — строки каталога об этом не знают.
                _viewModel.RefreshInstalledIfChanged();
            }
            if (_viewModel.IsInitialLoadDone && _lastSourceOrderVersion != SourceOrderService.Version)
            {
                // Порядок источников меняли, пока вкладка была выгружена — запускаем
                // обещанную перепроверку доступности сейчас, при открытии вкладки.
                _viewModel.OnSourceOrderChanged();
                _lastSourceOrderVersion = SourceOrderService.Version;
            }
        }

        private void OnAppSettingsChanged() => _viewModel.UpdateTimeouts();

        /// <summary>Пересчитать строки, если что-то поставили или удалили мимо каталога.</summary>
        public void RefreshInstalledIfChanged() => _viewModel.RefreshInstalledIfChanged();

        public void AddLocalInstallerApp(AppInfo app) => _viewModel.AddLocalInstallerApp(app);

        /// <summary>Установка набора по заданию тихого режима — см. <see cref="UnattendedRequest"/>.</summary>
        public System.Threading.Tasks.Task<UnattendedReport> RunUnattendedAsync(UnattendedRequest request) =>
            _viewModel.RunUnattendedAsync(request);

        /// <summary>Отмечает в каталоге программы готового набора (с «Обзора»). Установку не начинает.</summary>
        public void ApplyAppSet(System.Collections.Generic.IReadOnlyList<string> appIds, string setTitle) =>
            TabInitGuard.Run(() => _viewModel.ApplyAppSetAsync(appIds, setTitle), "CatalogTab.ApplyAppSet");
    }
}
