using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ven4Tools.Services;
using Ven4Tools.Services.WindowsUpdate;
using Ven4Tools.Shared;
using Ven4Tools.Views;
using Ven4Tools.Views.Tabs;

namespace Ven4Tools
{
    /// <summary>
    /// Главное окно — координатор: навигация по вкладкам, индикаторы в шапке и
    /// подключение выделенных контроллеров. Собственной прикладной логики не держит:
    /// трей — <see cref="TrayIconController"/>, закреплённые приложения —
    /// <see cref="PinsStripController"/> и <see cref="PinnedAppsService"/>,
    /// перетаскивание установщиков — <see cref="InstallerDropHandler"/>,
    /// маскот — <see cref="MascotController"/>, журнал — <see cref="GlobalLogController"/>.
    /// </summary>
    public partial class MainWindow : Window
    {
        private bool _categorySelectionShown = false;
        private string _currentTab = "catalog";
        private bool _feedbackShown = false;
        // Закрытие главного окна подтверждено (Closing не отменён) — см. окно отзыва.
        private bool _closeConfirmed;
        // «Прервать установку?» уже подтверждено: на prerelease после окна отзыва Close()
        // вызывается повторно, и без флага тот же вопрос всплывал второй раз.
        private bool _installAbortConfirmed;
        // Выход подтверждён из меню трея (ForceExit) — Closing при Shutdown ничего не спрашивает.
        private bool _exitConfirmed;

        private CatalogTab?    _catalogTab;
        private InstalledTab?  _installedTab;
        private SystemTab?     _systemTab;
        private DiagnosticsTab? _diagnosticsTab;
        private BenchmarkTab?  _benchmarkTab;
        private WindowsUpdateTab? _windowsUpdateTab;
        private OfficeTab?     _officeTab;
        private ActivationTab? _activationTab;
        private AboutTab?      _aboutTab;
        private NetworkTab?    _networkTab;
        private HistoryTab?    _historyTab;
        private DebloaterTab?  _debloaterTab;
        private StartupTab?    _startupTab;
        private PersonalizationTab? _personalizationTab;
        private DiskSpaceTab?  _diskSpaceTab;

        private readonly GlobalLogController _globalLog;
        private readonly MascotController _mascot;
        private readonly PinsStripController _pins;
        private readonly InstallerDropHandler _drop;
        private readonly TrayIconController _tray;

        private DispatcherTimer? _activeTasksTimer;
        private ActiveTasksState? _lastActiveTasksState;

        /// <summary>
        /// Что показывает пилюля активных задач. Фоновое скачивание обновлений Windows —
        /// отдельное состояние, а не «выполняется установка»: оно ничего не устанавливает
        /// и ничего не блокирует, но идти может десятки минут, и пользователь должен
        /// видеть, что клиент в это время занят сетью и диском.
        /// </summary>
        private enum ActiveTasksState { Idle, Installing, DownloadingWindowsUpdates }

        public MainWindow()
        {
            InitializeComponent();
            var reviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            reviewTimer.Tick += async (_, _) => await WeeklyReview.RunAsync(false);
            Loaded += async (_, _) => { reviewTimer.Start(); await WeeklyReview.RunAsync(false); };
            Closed += (_, _) => reviewTimer.Stop();
            FitToWorkArea();
            // Три числа, как пишутся версии релизов: «6.5.1», а не «6.5.1.0».
            txtSidebarVersion.Text = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "—";
            MotionService.Enabled = Environment.GetEnvironmentVariable("VEN4TOOLS_REDUCE_MOTION") != "1"
                                    && !ProfileService.Current.ReduceMotion;
            Loaded += (_, _) => MotionService.FadeIn(this);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != System.Windows.Input.Key.K || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control) return;
                e.Handled = true;
                SearchTasks(this, e);
            };

            // Контроллеры создаются до проверки прав: окно уже показано, а XAML-события
            // (drag&drop, кнопки журнала) могут прийти и на пути аварийного перезапуска.
            _globalLog = new GlobalLogController(lstGlobalLog);
            _mascot    = new MascotController(imgMascot);
            _pins      = new PinsStripController(pnlPins, wrapPins, this,
                             () => _catalogTab?.SelectedInstallDrive
                                   ?? System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\",
                             () => _catalogTab?.RefreshInstalledIfChanged());
            // Именованный обработчик — отписываемся в OnClosed. Источник изменения —
            // либо сама полоса (снятие пина), либо кнопка 📌 в открытой карточке
            // приложения (AppCardViewModel.TogglePinCommand) — у карточки нет прямой
            // ссылки на _pins, только на общий сервис.
            PinnedAppsService.Changed += OnPinsChanged;
            // «Параноидальный режим» меняет индикатор связи, а события сети при этом нет.
            ProfileService.Changed += OnProfileChanged;
            _drop      = new InstallerDropHandler(this, pnlDropOverlay,
                             app => _catalogTab?.AddLocalInstallerApp(app));
            _tray      = new TrayIconController(Dispatcher, ShowFromTray, ForceExit);

            AppLogger.MessageReceived += _globalLog.Append;

            if (!IsRunAsAdmin())
            {
                RestartAsAdmin();
                return;
            }

            // Защита игр с античитом: уведомления — в трее, не окном поверх игры. Драйвер
            // датчиков, оставшийся включённым после сбоя прошлого запуска, выключается сразу.
            AntiCheatGuard.Notify = (title, body) => _tray.ShowBalloon(10000, title, body);
            AntiCheatGuard.Start();
            _ = HardwareSensorService.Instance.ReleaseDriverAsync();
            // Ждём в фоновом потоке: продолжения внутри ReleaseDriverAsync иначе ждали бы
            // этот же, заблокированный поток окна, и выход висел бы до таймаута.
            Application.Current.Exit += (_, _) =>
                System.Threading.Tasks.Task.Run(() => HardwareSensorService.Instance.ReleaseDriverAsync())
                    .Wait(TimeSpan.FromSeconds(5));

            // Окно открывается на «Обзоре», но каталог создаётся сразу: его загрузка
            // стартует здесь, а не при первом открытии, — к моменту перехода список уже готов.
            NavigateToCatalog(null, null);
            NavigateToOverview(null, null);

            Loaded += (s, e) => ShowCategorySelectionIfNeeded();
            Loaded += (s, e) =>
            {
                _tray.Initialize();
                _pins.Refresh();
            };
            Loaded += (s, e) =>
            {
                ConnectivityMonitor.Start();
                // Именованный обработчик — отписываемся в OnClosed, чтобы не было утечки
                ConnectivityMonitor.StatusChanged += OnConnectivityChanged;
                UpdateTabVisibility();
            };
            Loaded += (_, _) =>
            {
                // Предзагрузка winget list в фоне — пока пользователь смотрит на каталог,
                // InstalledTab уже готов и откроется мгновенно
                InstalledTab.StartPreload();
            };
            Loaded += (_, _) =>
            {
                // Каталоги установщиков прошлых сеансов в %SystemRoot%\Temp — в фоне,
                // обход не должен задерживать окно.
                _ = Task.Run(() =>
                {
                    int removed = Helpers.InstallerTempDirectory.CleanupStale(DateTime.UtcNow, TimeSpan.FromHours(6));
                    if (removed > 0)
                        AppLogger.Write($"🧹 Удалены временные каталоги установщиков прошлых сеансов: {removed}");
                });
            };
            Loaded += (s, e) =>
            {
                // Именованный обработчик — отписываемся в OnClosed, чтобы не было утечки
                WindowsUpdateBackgroundService.CountChanged += OnWindowsUpdateCountChanged;
                OnWindowsUpdateCountChanged();
            };
            Loaded += (_, _) =>
            {
                // Пилюля «Нет активных задач» отражает общий семафор установки
                // (InstallationService.IsBusy) — тот же, что используют каталог,
                // история, «Установленные» и установка патчей Windows Update, — плюс
                // отдельным состоянием фоновое скачивание патчей. Поллинг, а не событие:
                // WaitAsync/Release разбросаны по многим местам, событие пришлось бы
                // добавлять в каждое — таймер безопаснее и ничего не трогает.
                _activeTasksTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _activeTasksTimer.Tick += (_, _) => UpdateActiveTasksIndicator();
                _activeTasksTimer.Start();
                UpdateActiveTasksIndicator();
            };

            // Пилюля активных задач красится императивно (см. UpdateActiveTasksIndicator),
            // а не DynamicResource-биндингом, и обновляется только при смене busy-состояния —
            // сама о переключении темы она не узнает. Тем же обработчиком перекрашивается
            // и «Центр активности»: значки уже написанных строк журнала — разовые снимки
            // ресурса (см. LogEntry.IconBrush). Именованный обработчик: отписываемся
            // в OnClosed, иначе статическое событие удержит окно от сборки мусора.
            ThemeService.ThemeChanged += OnThemeChanged;
            Activated += (_, _) =>
            {
                var (theme, linked) = SharedAppearance.Read();
                if (!linked || theme == null || ProfileService.Current.Theme == theme) return;
                if (_systemTab?.DataContext is ViewModels.SystemViewModel vm) vm.ThemeTag = theme;
                else
                {
                    ProfileService.Current.Theme = theme;
                    ProfileService.Save();
                    ThemeService.Apply(theme);
                }
            };
        }

        // Установка приоритетнее скачивания: одновременно они возможны (разные
        // семафоры), но установка — то, что пользователь запустил сам и ждёт.
        private static ActiveTasksState CurrentActiveTasksState()
        {
            if (InstallationService.IsBusy) return ActiveTasksState.Installing;
            if (WindowsUpdateService.IsDownloadingInBackground) return ActiveTasksState.DownloadingWindowsUpdates;
            return ActiveTasksState.Idle;
        }

        private void UpdateActiveTasksIndicator()
        {
            var state = CurrentActiveTasksState();
            if (_lastActiveTasksState == state) return;
            _lastActiveTasksState = state;
            PaintActiveTasksIndicator(state);
        }

        private void PaintActiveTasksIndicator(ActiveTasksState state)
        {
            txtActiveTasks.Text = state switch
            {
                ActiveTasksState.Installing => "Выполняется установка",
                ActiveTasksState.DownloadingWindowsUpdates => "Скачиваются обновления Windows",
                _ => "Нет активных задач"
            };
            var brush = state != ActiveTasksState.Idle
                ? (Brush)FindResource("AccentColor")
                : (Brush)FindResource("TextSecondary");
            txtActiveTasks.Foreground = brush;
            dotActiveTasks.Fill = brush;
        }

        // Состояние не изменилось — изменились цвета, поэтому перекрашиваем напрямую,
        // не сбрасывая _lastActiveTasksBusy (сброс полагался бы на следующий тик таймера).
        // Индикатор соединения перекрашиваем по той же причине: он присваивает кисть
        // локальным значением, а локальное значение в WPF перекрывает DynamicResource
        // из разметки — сам по себе он новую тему не увидит. Полоса закреплённых
        // приложений пересобирается целиком (карточки строятся в C# разовым
        // FindResource) — тем же вызовом, что и на PinnedAppsService.Changed.
        private void OnThemeChanged() => Dispatcher.Invoke(() =>
        {
            PaintActiveTasksIndicator(CurrentActiveTasksState());
            UpdateConnectionIndicator();
            _pins.Refresh();
            _globalLog.RefreshThemeBrushes();
            // Маскот есть только у «веб»-темы, а решается это лишь при переходе между
            // вкладками — без этого после смены темы он оставался в прежнем состоянии.
            _mascot.Show(_currentTab);
        });

        private void OnConnectivityChanged(bool online) =>
            Dispatcher.Invoke(() => UpdateTabVisibility());

        private void OnProfileChanged() => Dispatcher.BeginInvoke(UpdateConnectionIndicator);

        private void OnPinsChanged() => Dispatcher.Invoke(() => _pins.Refresh());

        private void OnWindowsUpdateCountChanged() => Dispatcher.Invoke(() =>
        {
            int count = WindowsUpdateBackgroundService.AvailableCount;
            txtWindowsUpdateBadge.Text = count > 99 ? "99+" : count.ToString();
            badgeWindowsUpdateCount.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });

        protected override void OnClosed(EventArgs e)
        {
            // Снимаем подписки на статические события, иначе окно не освобождается GC
            AppLogger.MessageReceived -= _globalLog.Append;
            ConnectivityMonitor.StatusChanged -= OnConnectivityChanged;
            WindowsUpdateBackgroundService.CountChanged -= OnWindowsUpdateCountChanged;
            PinnedAppsService.Changed -= OnPinsChanged;
            ProfileService.Changed -= OnProfileChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            _tray.UnregisterNotifier();
            _activeTasksTimer?.Stop();
            base.OnClosed(e);
        }

        // ── Навигация ─────────────────────────────────────────────────────────────

        private void NavigateToCatalog(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnCatalogTab);
            if (sender != null) AppLogger.Write("📂 Открыта вкладка: Каталог");
            if (_catalogTab == null)
            {
                _catalogTab = new CatalogTab();
                _catalogTab.SwitchToUpdatesRequested += () =>
                {
                    if (_installedTab == null) _installedTab = new InstalledTab();
                    _installedTab.ShowUpdatesFilter();
                    NavigateToInstalled(null, null);
                };
            }
            MainFrame.Content = (_catalogTab);
            UpdateMascot("catalog");
        }

        private void NavigateToNetwork(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnNetworkTab);
            AppLogger.Write("📂 Открыта вкладка: Сеть");
            if (_networkTab == null) _networkTab = new NetworkTab();
            MainFrame.Content = (_networkTab);
            UpdateMascot("network");
        }

        private void NavigateToInstalled(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnInstalledTab);
            if (sender != null) AppLogger.Write("📂 Открыта вкладка: Установленные");
            if (_installedTab == null) _installedTab = new InstalledTab();
            MainFrame.Content = (_installedTab);
            UpdateMascot("installed");
        }

        private void NavigateToSystem(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnSystemTab);
            AppLogger.Write("📂 Открыта вкладка: Настройки");
            if (_systemTab == null) _systemTab = new SystemTab();
            MainFrame.Content = (_systemTab);
            UpdateMascot("system");
        }

        private void NavigateToDiagnostics(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnDiagnosticsTab);
            if (sender != null) AppLogger.Write("📂 Открыта вкладка: Диагностика");
            if (_diagnosticsTab == null)
            {
                _diagnosticsTab = new DiagnosticsTab();
                // Найденные ошибки Windows Update — повод сразу открыть вкладку
                // обновлений; тот же приём, что у OfficeTab.GoToActivation.
                _diagnosticsTab.GoToWindowsUpdate += () => NavigateToWindowsUpdate(null, null);
            }
            MainFrame.Content = (_diagnosticsTab);
            UpdateMascot("system"); // отдельного маскота для этой вкладки нет — используем нейтрального "system"
        }

        private void NavigateToBenchmark(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnBenchmarkTab);
            AppLogger.Write("📂 Открыта вкладка: Бенчмарк");
            if (_benchmarkTab == null) _benchmarkTab = new BenchmarkTab();
            MainFrame.Content = (_benchmarkTab);
            UpdateMascot("system"); // отдельного маскота для этой вкладки нет — используем нейтрального "system"
        }

        private void NavigateToWindowsUpdate(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnWindowsUpdateTab);
            if (sender != null) AppLogger.Write("📂 Открыта вкладка: Windows Update");
            if (_windowsUpdateTab == null)
            {
                _windowsUpdateTab = new WindowsUpdateTab();
                // Обратный переход: проверка обновлений ничего не дала — причины
                // ищутся в журнале ошибок на вкладке «Диагностика».
                _windowsUpdateTab.GoToDiagnostics += () => NavigateToDiagnostics(null, null);
            }
            MainFrame.Content = (_windowsUpdateTab);
            UpdateMascot("system"); // отдельного маскота для этой вкладки пока нет — используем нейтрального "system"
        }

        private void NavigateToOffice(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnOfficeTab);
            AppLogger.Write("📂 Открыта вкладка: Office");
            if (_officeTab == null)
            {
                _officeTab = new OfficeTab();
                _officeTab.GoToActivation += () => NavigateToActivation(null, null);
            }
            MainFrame.Content = (_officeTab);
            UpdateMascot("office");
        }

        private void NavigateToActivation(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnActivationTab);
            if (sender != null) AppLogger.Write("📂 Открыта вкладка: Лицензия");
            if (_activationTab == null) _activationTab = new ActivationTab();
            MainFrame.Content = (_activationTab);
            UpdateMascot("system"); // вкладка только показывает состояние лицензий — отдельного маскота у неё нет
        }

        private void NavigateToAbout(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnAboutTab);
            AppLogger.Write("📂 Открыта вкладка: О программе");
            if (_aboutTab == null) _aboutTab = new AboutTab();
            MainFrame.Content = (_aboutTab);
            UpdateMascot("about");
        }

        /// <summary>
        /// Индикатор соединения в боковой панели. Текст и цвет были захардкожены в
        /// разметке («Интернет доступен», зелёный) и не менялись никогда — при
        /// пропаже сети или включённом принудительном офлайне панель продолжала
        /// уверять, что интернет есть, хотя вкладки в этот же момент скрывались.
        /// Формулировки и цветовая логика повторяют индикатор на вкладке
        /// «Настройки» (<see cref="ViewModels.SystemViewModel.UpdateConnectivityStatus"/>),
        /// только короче — пилюля в панели узкая.
        /// </summary>
        private void UpdateConnectionIndicator()
        {
            bool offlineForced = OfflineService.IsOffline;
            bool onlineForced  = ProfileService.Current.ForceOnlineMode;
            bool online        = ConnectivityMonitor.IsOnline;

            string text;
            string brushKey;
            if (offlineForced)
            {
                text = "Принудительный офлайн";
                brushKey = "StatusWarning";
            }
            else if (ProfileService.Current.ParanoidMode)
            {
                // В этом режиме связь не опрашивается, «доступен» было бы выдумкой.
                text = "Связь не проверяется";
                brushKey = "TextSecondary";
            }
            else if (!online && onlineForced)
            {
                text = "Онлайн-режим принудительно";
                brushKey = "StatusWarning";
            }
            else if (!online)
            {
                text = "Интернет недоступен";
                brushKey = "StatusDanger";
            }
            else
            {
                text = "Интернет доступен";
                brushKey = "StatusSuccess";
            }

            var brush = (Brush)FindResource(brushKey);
            txtConnectionStatus.Text = text;
            txtConnectionStatus.Foreground = brush;
            dotConnectionStatus.Fill = brush;
        }

        public void UpdateTabVisibility()
        {
            bool online    = ConnectivityMonitor.IsEffectivelyOnline && !OfflineService.IsOffline;

            // Индикатор соединения обновляем здесь же: этот метод вызывается на смену
            // статуса сети (OnConnectivityChanged), при старте и при переключении
            // офлайн/принудительно-онлайн на вкладке «Настройки» — ровно тот же набор
            // событий, от которого зависит и текст индикатора.
            UpdateConnectionIndicator();

            // Вкладки, работающие только при наличии сети
            // «Лицензия» в их число не входит: состояние активации читается с самого
            // компьютера, сеть для этого не нужна.
            btnOfficeTab.Visibility     = online ? Visibility.Visible : Visibility.Collapsed;
            // «Сеть» нужна именно тогда, когда интернет пропал, поэтому без связи она
            // остаётся. Скрывает её только офлайн режим, включённый самим человеком.
            btnNetworkTab.Visibility    = OfflineService.IsOffline ? Visibility.Collapsed : Visibility.Visible;

            btnHistoryTab.Visibility = Visibility.Visible;

            if (!online)
            {
                string reason = !ConnectivityMonitor.IsEffectivelyOnline
                    ? "🔌 Нет интернета — часть вкладок скрыта"
                    : "🔌 Офлайн режим — часть вкладок скрыта";
                AppLogger.Write(reason);

                if (_currentTab == "office" || (_currentTab == "network" && OfflineService.IsOffline))
                    NavigateToCatalog(null, null);
            }

        }

        // ── Debloater tab ─────────────────────────────────────────────────────────

        private void NavigateToDebloater(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnDebloaterTab);
            AppLogger.Write("📂 Открыта вкладка: Очистка");
            if (_debloaterTab == null) _debloaterTab = new DebloaterTab();
            MainFrame.Content = (_debloaterTab);
            UpdateMascot("debloater");
        }

        private void NavigateToPersonalization(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnPersonalizationTab);
            AppLogger.Write("📂 Открыта вкладка: Персонализация");
            _personalizationTab ??= new PersonalizationTab();
            MainFrame.Content = _personalizationTab;
            UpdateMascot("debloater");
        }

        // «Автозагрузка» и «Место и файлы» раньше были вкладками «Очистки».
        private void NavigateToStartup(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnStartupTab);
            AppLogger.Write("📂 Открыта вкладка: Автозагрузка");
            _startupTab ??= new StartupTab();
            MainFrame.Content = _startupTab;
            UpdateMascot("debloater");
        }

        private void NavigateToDiskSpace(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnDiskSpaceTab);
            AppLogger.Write("📂 Открыта вкладка: Место и файлы");
            _diskSpaceTab ??= new DiskSpaceTab();
            MainFrame.Content = _diskSpaceTab;
            UpdateMascot("debloater");
        }

        /// <summary>
        /// Гарантирует создание вкладки Debloater (без перехода на неё) и возвращает её —
        /// нужно снапшотам конфигурации, чтобы прочитать/применить твики даже если
        /// пользователь ни разу не открывал вкладку «Очистка» за эту сессию.
        /// </summary>
        public DebloaterTab EnsureDebloaterTab()
        {
            if (_debloaterTab == null) _debloaterTab = new DebloaterTab();
            return _debloaterTab;
        }

        // ── History tab ───────────────────────────────────────────────────────────

        private void NavigateToHistory(object? sender, RoutedEventArgs? e)
        {
            SetActiveButton(btnHistoryTab);
            AppLogger.Write("📂 Открыта вкладка: История");
            if (_historyTab == null)
            {
                _historyTab = new HistoryTab();
                _historyTab.RetryRequested += ids =>
                {
                    if (InstallationService.IsBusy) return;
                    NavigateToCatalog(this, null);
                    _catalogTab!.ApplyAppSet(ids, Tr("Повторная установка"));
                };
            }
            MainFrame.Content = (_historyTab);
            _ = _historyTab.RefreshAsync().ContinueWith(
                t => AppLogger.Write(t.Exception!, "Ошибка обновления вкладки истории"),
                TaskContinuationOptions.OnlyOnFaulted);
            UpdateMascot("history");
        }

        // ── Трей ──────────────────────────────────────────────────────────────────

        private void ShowFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>
        /// Лаунчер просит закрыть клиент (обновление, перенос, починка). Обычное закрытие при
        /// «Сворачивать в трей» только прячет окно, и согласие человека срывалось по таймауту.
        /// Об идущей установке спрашивает сам выход.
        /// </summary>
        internal void CloseByLauncher()
        {
            if (ProfileService.Current.MinimizeToTray && _tray.IsAvailable) ForceExit();
            else Close();
        }

        private void ForceExit()
        {
            // «Выход» из меню трея обходил предупреждение окна (Window_Closing_Extended)
            // и молча обрывал идущую установку. Тот же вопрос, что при закрытии окна.
            if (!App.IsSilentRun && (_catalogTab?.IsInstalling == true || InstallationService.IsBusy)
                && MessageBox.Show(
                    "Идёт установка приложений.\n\nЗакрыть программу и прервать установку?",
                    "Установка в процессе",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
            // Application.Shutdown тоже проходит через Closing окна, но отмену там WPF
            // игнорирует: второй вопрос был бы лишним и ничего бы не решал.
            _exitConfirmed = true;
            _tray.Dispose();
            ConnectivityMonitor.Stop();
            Application.Current.Shutdown();
        }

        // Единственный обработчик Closing (подключён в XAML) — объединяет сворачивание
        // в трей, предупреждение об активной установке и окно отзыва на prerelease.
        private void Window_Closing_Extended(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Тихий режим завершается сам, по окончании установки: ни сворачивания в
            // трей, ни вопросов, ни окна отзыва при этом быть не должно.
            if (App.IsSilentRun || _exitConfirmed) return;

            // При сворачивании в трей окно не закрывается — установка продолжается,
            // предупреждение и окно отзыва не нужны. Если иконку создать не удалось
            // (см. TrayIconController.Initialize) — сворачивать некуда, окно должно
            // закрыться штатно, иначе процесс зависает без окна и без иконки.
            if (ProfileService.Current.MinimizeToTray && _tray.IsAvailable)
            {
                e.Cancel = true;
                Hide();
                _tray.ShowBalloon(2000, "Ven4Tools",
                    "Приложение свёрнуто в трей. Двойной клик для открытия.");
                return;
            }

            // Предупреждение при закрытии во время активной установки. Не только пачка
            // каталога: общий семафор держат и «Установленные» (обновление/удаление/
            // импорт), и история, и карточка приложения, и пины, и Office, и установка
            // патчей Windows Update — закрытие посреди любой из них обрывало установку
            // молча. Пачку каталога проверяем отдельно: она поднимает IsInstalling ещё
            // до захвата семафора (диалог точки восстановления).
            if (!_installAbortConfirmed && (_catalogTab?.IsInstalling == true || InstallationService.IsBusy))
            {
                var res = MessageBox.Show(
                    "Идёт установка приложений.\n\nЗакрыть программу и прервать установку?",
                    "Установка в процессе",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning);

                // OK — закрыть, Отмена — продолжить работу
                if (res != MessageBoxResult.OK)
                {
                    e.Cancel = true;
                    return;
                }
                _installAbortConfirmed = true;
            }

            // На prerelease-канале перед выходом один раз показываем окно отзыва;
            // после его закрытия Close() вызывается повторно и приложение завершается.
            // В параноидальном режиме окно не показываем вовсе: FeedbackService в нём
            // ничего не отправляет, а написанный отзыв лёг бы в pending_feedback.json
            // и ушёл бы на сервер позже — при первом же старте с выключенным режимом.
            if (ChannelService.IsPreRelease && !_feedbackShown && !ProfileService.Current.ParanoidMode)
            {
                e.Cancel = true;
                _feedbackShown = true;
                var fw = new Views.FeedbackWindow { Owner = this };
                // Окно отзыва немодальное: пользователь может ещё раз закрыть главное
                // окно, не закрывая отзыв, — тогда отзыв закрывается как дочернее уже
                // во время закрытия главного, и повторный Close() бросил бы
                // InvalidOperationException («нельзя вызывать Close во время закрытия»).
                fw.Closed += (_, _) => { if (!_closeConfirmed) Close(); };
                fw.Show();
                return;
            }

            _closeConfirmed = true;
            _tray.Dispose();
            ConnectivityMonitor.Stop();
        }

        // ── Подключение XAML-событий к контроллерам ───────────────────────────────

        private void MainArea_DragEnter(object sender, DragEventArgs e) => _drop.DragEnter(e);

        private void MainArea_DragOver(object sender, DragEventArgs e) => _drop.DragOver(e);

        private void MainArea_DragLeave(object sender, DragEventArgs e) => _drop.DragLeave(e);

        private void MainArea_Drop(object sender, DragEventArgs e) => _drop.Drop(e);

        private void BtnClearGlobalLog_Click(object sender, RoutedEventArgs e) => _globalLog.Clear();

        private void CopyGlobalLog_Click(object sender, RoutedEventArgs e) => _globalLog.CopySelectedOrAll();

        // ── Прочее ────────────────────────────────────────────────────────────────

        private void UpdateMascot(string tabName)
        {
            _currentTab = tabName;
            _mascot.Show(tabName);
        }

        private void SetActiveButton(Button activeButton)
        {
            var buttons = new[] { btnOverviewTab, btnCatalogTab, btnInstalledTab, btnSystemTab, btnDiagnosticsTab, btnBenchmarkTab, btnOfficeTab, btnActivationTab, btnAboutTab, btnNetworkTab, btnHistoryTab, btnDebloaterTab, btnStartupTab, btnDiskSpaceTab, btnWindowsUpdateTab, btnPersonalizationTab };
            foreach (var btn in buttons)
            {
                if (btn != null) btn.Style = (Style)FindResource("NavButtonStyle");
            }
            activeButton.Style = (Style)FindResource("ActiveNavButtonStyle");
            OnNavigated(activeButton);
            MotionService.Pulse(activeButton, 1.02, 140);
            Dispatcher.BeginInvoke(new Action(() => MotionService.SlideIn(MainFrame, 6, 160)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private bool IsRunAsAdmin()
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        private void RestartAsAdmin()
        {
            var exeName = Process.GetCurrentProcess().MainModule?.FileName;
            if (exeName != null)
            {
                // Освобождаем мьютекс единственного экземпляра ДО запуска повышенной
                // копии — иначе она может увидеть его ещё занятым и выйти как
                // «уже запущено», и не останется ни одного рабочего экземпляра.
                App.ReleaseSingleInstanceMutex();
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = exeName, UseShellExecute = true, Verb = "runas" });
                }
                catch
                {
                    // Пользователь отклонил UAC — повышенная копия не стартовала.
                    // Возвращаем мьютекс, чтобы состояние единственного экземпляра
                    // оставалось согласованным до завершения процесса.
                    App.ReacquireSingleInstanceMutex();
                }
            }
            // Конструктор окна вышел до инициализации вкладок, а окно уже показано —
            // без прав администратора клиент неработоспособен, поэтому завершаемся
            // в любом случае.
            Application.Current.Shutdown();
        }

        /// <summary>Установка набора по заданию из командной строки — см. <see cref="UnattendedRequest"/>.</summary>
        public System.Threading.Tasks.Task<UnattendedReport> RunUnattendedAsync(UnattendedRequest request)
        {
            NavigateToCatalog(null, null);
            return _catalogTab!.RunUnattendedAsync(request);
        }

        private void ShowCategorySelectionIfNeeded()
        {
            // Запуск по заданию (набор с флешки, restore.cmd, тихий режим): выбор режима
            // каталога откладывается до обычного запуска. В тихом режиме модальное окно
            // ждало бы ответа, которого не будет, а с окном оно встаёт перед возвратом
            // набора и задерживает то, ради чего человек запустил набор.
            if (App.Unattended != null) return;
            if (_categorySelectionShown) return;
            if (ProfileService.Current.HasSelectedCategory) return;
            _categorySelectionShown = true;

            var win = new CategorySelectionWindow { Owner = this };
            if (win.ShowDialog() != true)
                _categorySelectionShown = false;
            else if (win.StartPage is string page && page != "overview")
                OpenFromOverview(page);
        }
    }
}
