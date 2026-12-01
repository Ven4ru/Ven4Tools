using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    /// <summary>Строка блока «Последние действия» на экране «Обзор».</summary>
    public sealed class OverviewHistoryRow
    {
        public string Title { get; init; } = "";
        public string Details { get; init; } = "";
    }

    /// <summary>
    /// Экран «Обзор»: что требует внимания и куда идти дальше.
    /// Сам ничего не проверяет и в сеть не ходит — только показывает то, что уже
    /// знают фоновые службы (обновления программ, Windows Update), загрузчик
    /// каталога и история установок, и подписывается на их изменения.
    /// </summary>
    public sealed class OverviewViewModel : ViewModelBase
    {
        /// <summary>Просьба открыть раздел: ключ тот же, что у главного окна.</summary>
        public event Action<string>? NavigateRequested;

        public ObservableCollection<OverviewHistoryRow> Recent { get; } = new();

        private string _summary = "";
        public string Summary { get => _summary; private set => SetField(ref _summary, value); }

        private string _appUpdatesStatus = "";
        public string AppUpdatesStatus { get => _appUpdatesStatus; private set => SetField(ref _appUpdatesStatus, value); }

        private string _appUpdatesHint = "";
        public string AppUpdatesHint { get => _appUpdatesHint; private set => SetField(ref _appUpdatesHint, value); }

        private bool _appUpdatesNeedAttention;
        public bool AppUpdatesNeedAttention { get => _appUpdatesNeedAttention; private set => SetField(ref _appUpdatesNeedAttention, value); }

        private string _windowsUpdateStatus = "";
        public string WindowsUpdateStatus { get => _windowsUpdateStatus; private set => SetField(ref _windowsUpdateStatus, value); }

        private string _windowsUpdateHint = "";
        public string WindowsUpdateHint { get => _windowsUpdateHint; private set => SetField(ref _windowsUpdateHint, value); }

        private bool _windowsUpdateNeedsAttention;
        public bool WindowsUpdateNeedsAttention { get => _windowsUpdateNeedsAttention; private set => SetField(ref _windowsUpdateNeedsAttention, value); }

        private string _clientVersion = "";
        public string ClientVersion { get => _clientVersion; private set => SetField(ref _clientVersion, value); }

        private string _catalogStatus = "";
        public string CatalogStatus { get => _catalogStatus; private set => SetField(ref _catalogStatus, value); }

        private bool _hasRecent;
        public bool HasRecent { get => _hasRecent; private set => SetField(ref _hasRecent, value); }

        public RelayCommand OpenCatalogCommand { get; }
        public RelayCommand OpenAppUpdatesCommand { get; }
        public RelayCommand OpenWindowsUpdateCommand { get; }
        public RelayCommand OpenDebloaterCommand { get; }
        public RelayCommand OpenDiagnosticsCommand { get; }
        public RelayCommand OpenHistoryCommand { get; }
        public RelayCommand OpenAboutCommand { get; }

        /// <summary>Окно «Перед переустановкой Windows» — открывается поверх «Обзора», без перехода в раздел.</summary>
        public RelayCommand OpenReinstallKitCommand { get; } = new(_ =>
            Views.ReinstallKitWindow.ShowFor(Application.Current));

        /// <summary>Готовый набор: ключ уходит в окно как «set:ключ» — тем же событием, что и переходы.</summary>
        public RelayCommand OpenReadySetCommand { get; }
        public const string ReadySetPrefix = "set:";
        public System.Collections.Generic.IReadOnlyList<ReadySet> ReadySetList => ReadySets.All;

        public OverviewViewModel()
        {
            OpenCatalogCommand = new RelayCommand(_ => NavigateRequested?.Invoke("catalog"));
            OpenAppUpdatesCommand = new RelayCommand(_ => NavigateRequested?.Invoke("updates"));
            OpenWindowsUpdateCommand = new RelayCommand(_ => NavigateRequested?.Invoke("windowsupdate"));
            OpenDebloaterCommand = new RelayCommand(_ => NavigateRequested?.Invoke("debloater"));
            OpenDiagnosticsCommand = new RelayCommand(_ => NavigateRequested?.Invoke("diagnostics"));
            OpenHistoryCommand = new RelayCommand(_ => NavigateRequested?.Invoke("history"));
            OpenAboutCommand = new RelayCommand(_ => NavigateRequested?.Invoke("about"));
            OpenReadySetCommand = new RelayCommand(key =>
            {
                if (key is string setKey) NavigateRequested?.Invoke(ReadySetPrefix + setKey);
            });

            ClientVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "—";
        }

        /// <summary>Подписки живут, пока экран показан: главное окно держит его весь сеанс.</summary>
        public void Attach()
        {
            // Повторный Loaded без Unloaded между ними не должен подписывать второй раз.
            Detach();
            UpdateBackgroundService.CountChanged += OnCountsChanged;
            WindowsUpdateBackgroundService.CountChanged += OnCountsChanged;
            CatalogLoaderService.CatalogReady += OnCatalogReady;
            InstallHistoryService.Instance.Changed += OnHistoryChanged;
            ProfileService.Changed += OnCountsChanged;
            Refresh();
        }

        public void Detach()
        {
            UpdateBackgroundService.CountChanged -= OnCountsChanged;
            WindowsUpdateBackgroundService.CountChanged -= OnCountsChanged;
            CatalogLoaderService.CatalogReady -= OnCatalogReady;
            InstallHistoryService.Instance.Changed -= OnHistoryChanged;
            ProfileService.Changed -= OnCountsChanged;
        }

        private void OnCountsChanged() => RunOnUi(RefreshStatuses);
        private void OnCatalogReady(Models.MasterCatalog _) => RunOnUi(RefreshStatuses);
        private void OnHistoryChanged() => RunOnUi(() => _ = RefreshRecentAsync());

        private static void RunOnUi(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }

        public void Refresh()
        {
            RefreshStatuses();
            _ = RefreshRecentAsync();
        }

        private void RefreshStatuses()
        {
            var profile = ProfileService.Current;
            bool backgroundOff = profile.ParanoidMode || OfflineService.IsOffline;

            (AppUpdatesStatus, AppUpdatesHint, AppUpdatesNeedAttention) =
                DescribeAppUpdates(UpdateBackgroundService.AvailableCount, profile.NotifyAppUpdates && !backgroundOff);

            (WindowsUpdateStatus, WindowsUpdateHint, WindowsUpdateNeedsAttention) =
                DescribeWindowsUpdate(WindowsUpdateBackgroundService.AvailableCount,
                    profile.WindowsUpdateMode != "NotSet" && !backgroundOff,
                    neverOpened: profile.WindowsUpdateMode == "NotSet" && !backgroundOff);

            var state = CatalogLoaderService.State;
            CatalogStatus = state.UsableCatalog is { } catalog
                ? $"версия {catalog.Version}, программ: {catalog.Apps.Count}"
                : "ещё не загружен";

            // Без проверки нельзя говорить «ничего не требует внимания».
            int windowsCount = WindowsUpdateBackgroundService.AvailableCount;
            bool notChecked = UpdateBackgroundService.AvailableCount < 0
                || windowsCount < 0 || (windowsCount == 0 && backgroundOff);
            Summary = DescribeSummary(AppUpdatesNeedAttention, WindowsUpdateNeedsAttention, notChecked);
        }

        /// <summary>
        /// Текст карточки обновлений программ. Чистая функция — покрыта тестами.
        /// <paramref name="count"/> = -1 означает «фоновая проверка ещё не отработала».
        /// </summary>
        internal static (string Status, string Hint, bool NeedsAttention) DescribeAppUpdates(int count, bool backgroundEnabled)
        {
            if (count > 0)
                return ($"Можно обновить: {count}", "Список — в «Установленных», с отметкой «Только с обновлениями».", true);
            if (count == 0)
                return ("Все программы актуальны", "По данным последней проверки.", false);
            return backgroundEnabled
                ? ("Проверка ещё не выполнялась", "Фоновая проверка запускается через несколько минут после старта.", false)
                : ("Фоновая проверка выключена", "Проверить вручную можно в «Установленных».", false);
        }

        /// <summary>
        /// Текст карточки Windows Update. Чистая функция — покрыта тестами.
        /// <paramref name="neverOpened"/> — режим ещё не выбран (раздел «Windows Update» и
        /// настройки ни разу не открывались): первая фоновая проверка сама закрепит режим
        /// «только уведомлять» (WindowsUpdateBackgroundService), до неё карточка говорит,
        /// что проверка ещё впереди.
        /// </summary>
        internal static (string Status, string Hint, bool NeedsAttention) DescribeWindowsUpdate(
            int count, bool backgroundEnabled, bool neverOpened = false)
        {
            if (count > 0)
                return ($"Найдено патчей: {count}", "Патчи никогда не ставятся без вашего решения.", true);
            if (neverOpened)
                return ("Первая проверка ещё не прошла", "Фоновая проверка начнётся вскоре после запуска — только уведомит, ничего не скачивая. Режим меняется в настройках «Windows Update».", false);
            if (count < 0 && backgroundEnabled)
                return ("Проверка ещё не выполнялась", "Фоновая проверка запускается через несколько минут после старта.", false);
            return backgroundEnabled
                ? ("Новых патчей не найдено", "Фоновая проверка идёт раз в шесть часов.", false)
                : ("Фоновая проверка выключена", "Проверить вручную можно на вкладке «Windows Update».", false);
        }

        internal static string DescribeSummary(bool appUpdates, bool windowsUpdate, bool notChecked = false)
        {
            if (appUpdates && windowsUpdate) return "Есть обновления программ и патчи Windows.";
            if (notChecked)
                return appUpdates ? "Есть обновления программ, остальное проверено не полностью."
                    : windowsUpdate ? "Есть патчи Windows, остальное проверено не полностью."
                    : "Обновления проверены не полностью.";
            if (appUpdates) return "Есть обновления программ, остальное в порядке.";
            if (windowsUpdate) return "Есть патчи Windows, остальное в порядке.";
            return "Ничего не требует внимания.";
        }

        private async Task RefreshRecentAsync()
        {
            try
            {
                var history = await InstallHistoryService.Instance.GetHistoryAsync();
                var rows = history
                    .OrderByDescending(h => h.InstalledAt)
                    .Take(4)
                    .Select(h => new OverviewHistoryRow
                    {
                        Title = HistoryTitle(h.Success, h.Source) + h.AppName,
                        Details = $"{SourceName(h.Source)} · {h.DateLabel}"
                    })
                    .ToList();

                Recent.Clear();
                foreach (var row in rows) Recent.Add(row);
                HasRecent = Recent.Count > 0;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[Обзор] История не прочитана: {ex.Message}");
            }
        }

        private static string HistoryTitle(bool success, string source) => source == Models.HistoryEntry.UpgradeSource
            ? (success ? "Обновлено: " : "Не удалось обновить: ")
            : (success ? "Установлено: " : "Не удалось установить: ");

        private static string SourceName(string source) => source switch
        {
            "winget" => "winget",
            "choco" => "Chocolatey",
            "direct" => "прямая ссылка",
            "cache" => "офлайн-кэш",
            "local" => "локальный файл",
            "all-sources" => "все источники",
            Models.HistoryEntry.UpgradeSource => "winget",
            Models.HistoryEntry.ImportSource => "импорт списка",
            _ => source
        };
    }
}
