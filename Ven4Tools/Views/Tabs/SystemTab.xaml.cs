using System.Windows;
using System.Windows.Controls;
using Ven4Tools.Services;
using Ven4Tools.Shared;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Views.Tabs
{
    /// <summary>
    /// Вкладка «Настройки» — тонкая обёртка над <see cref="SystemViewModel"/>.
    /// Вся логика перенесена в ViewModel при MVVM-миграции (2026-08-26, девятая
    /// вкладка после Debloater/History/About/Activation/Network/Office/Installed/
    /// Diagnostics). Три делегата (OwnerWindowProvider/DebloaterTabProvider/
    /// RefreshTabVisibility) и подписки на события ThemeApplied/
    /// ConnectivityStatusUpdated/CacheLogAppended — единственное, что остаётся
    /// здесь, потому что требует живой Window/UIElement, которого у VM нет.
    /// </summary>
    public partial class SystemTab : UserControl
    {
        private readonly SystemViewModel _viewModel = new();
        private bool _initialized = false;
        private bool _connSubscribed = false;

        public SystemTab()
        {
            InitializeComponent();
            DataContext = _viewModel;
            bool english = LocalizationService.Current == "en";
            StatisticsPreview.Visibility = Visibility.Visible;
            StatisticsPreview.Header = english ? "Installation statistics" : "Статистика установок";
            StatisticsNotice.Text = english
                ? "To improve the catalog and Popular rankings we send the catalog code after a successful install and the consent version. The server sees your IP. No account or device ID. Uncheck anytime to stop sharing. All features remain available."
                : "Для улучшения каталога и раздела «Популярные» отправляются код программы после успешной установки и версия согласия. Сервер видит IP. Без аккаунта и ID устройства. Для отзыва снимите флажок. Передача прекратится, все функции останутся доступны.";
            ConsentLinkText.Text = english ? "Read the separate consent" : "Прочитать отдельное согласие";
            ConsentLink.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://ven4tools.ru/install-consent.html") { UseShellExecute = true }); }
                catch { StatisticsNotice.Text = "https://ven4tools.ru/install-consent.html"; }
            };
            StatisticsConsent.Content = english ? "Share installation statistics with ven4tools.ru"
                : "Согласен передавать статистику установок на ven4tools.ru";
            StatisticsConsent.IsChecked = InstallStatistics.Enabled;
            CheckStatistics.Content = english ? "Show last delivery status" : "Показать результат последней отправки";
            CheckStatistics.ToolTip = english ? "Show the last status in this session without sending data." : "Показать последнее состояние статистики в этом сеансе без отправки данных.";
            CheckStatistics.Click += (_, _) => StatisticsResult.Text = InstallStatistics.Diagnostic(english);
            bool restoringChoice = false;
            StatisticsConsent.Checked += SaveChoice;
            StatisticsConsent.Unchecked += SaveChoice;
            void SaveChoice(object sender, RoutedEventArgs args)
            {
                StatisticsResult.Text = string.Empty;
                if (restoringChoice || InstallStatistics.Set(StatisticsConsent.IsChecked == true)) return;
                restoringChoice = true;
                StatisticsConsent.IsChecked = InstallStatistics.Enabled;
                restoringChoice = false;
                StatisticsNotice.Text = english ? "Could not save your choice."
                    : "Не удалось сохранить выбор.";
            }

            _viewModel.OwnerWindowProvider = () => Window.GetWindow(this);
            _viewModel.DebloaterTabProvider = () => Window.GetWindow(this) is MainWindow mw ? mw.EnsureDebloaterTab() : null;
            _viewModel.RefreshTabVisibility = () => { if (Window.GetWindow(this) is MainWindow mw) mw.UpdateTabVisibility(); };

            _viewModel.ThemeApplied += () => MotionService.CrossFade((UIElement?)Window.GetWindow(this) ?? this, 220);
            _viewModel.ConnectivityStatusUpdated += () => MotionService.Pulse(pnlConnStatus, 1.015, 160);
            _viewModel.CacheLogAppended += () => txtCacheLog.ScrollToEnd();

            Loaded += SystemTab_Loaded;
            Unloaded += SystemTab_Unloaded;
        }

        private void OnConnectivityChanged(bool online) => Dispatcher.Invoke(_viewModel.UpdateConnectivityStatus);

        private void SystemTab_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_connSubscribed)
            {
                ConnectivityMonitor.StatusChanged -= OnConnectivityChanged;
                _connSubscribed = false;
            }
        }

        private void SystemTab_Loaded(object sender, RoutedEventArgs e)
        {
            // Переподписка при каждом показе вкладки (после Unloaded подписка снимается)
            if (!_connSubscribed)
            {
                ConnectivityMonitor.StatusChanged += OnConnectivityChanged;
                _connSubscribed = true;
            }
            _viewModel.UpdateConnectivityStatus();

            TabInitGuard.RunOnce(ref _initialized, _viewModel.InitializeAsync,
                "SystemTab.InitializeAsync");
        }
    }
}
