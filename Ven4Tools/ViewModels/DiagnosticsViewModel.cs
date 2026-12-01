using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Ven4Tools.Helpers;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    /// <summary>Одна строка-результат (диски / ошибки Windows Update) — текст и цвет.</summary>
    public sealed class DiagnosticsTextRow : ViewModelBase
    {
        public required string Text { get; init; }

        /// <summary>
        /// Ключ темы, а не готовая кисть: <c>BrushResolver</c> делает разовый
        /// <c>TryFindResource</c>, и запомненная кисть навсегда оставила бы строку
        /// в цвете темы, активной в момент диагностики. Результаты живут на вкладке
        /// до следующего запуска — то есть переживают любое число переключений темы.
        /// </summary>
        public required string ForegroundKey { get; init; }

        public Brush Foreground => BrushResolver.Resolve(ForegroundKey);

        /// <summary>
        /// Перечитать цвет по прежнему ключу после смены темы. Строка подписывается
        /// на <c>ThemeService.ThemeChanged</c> не сама: строки пересоздаются при
        /// каждом запуске диагностики, и подписка каждой на статическое событие
        /// удерживала бы их все от сборки мусора. Обходит коллекции единственный
        /// долгоживущий владелец — <see cref="DiagnosticsViewModel"/>.
        /// </summary>
        internal void RefreshThemeBrushes() => OnPropertyChanged(nameof(Foreground));
    }

    /// <summary>Одна карточка нештатного завершения работы (история перезагрузок).</summary>
    public sealed class RebootCardInfo
    {
        public required string Header { get; init; }
        public required string RawDetails { get; init; }

        // ── Синий экран понятным языком (только у карточек BSOD) ─────────────────
        // Заполняет BuildRebootCard (DiagnosticsViewModel.RebootHistory.cs) по словарю
        // кодов; у остальных карточек поля пустые и блок расшифровки скрыт.

        /// <summary>«IRQL_NOT_LESS_OR_EQUAL · 0x0000000A» или «код 0x… — не из словаря».</summary>
        public string BsodTitle { get; init; } = "";
        public string BsodCause { get; init; } = "";
        public string BsodCheck { get; init; } = "";
        public string BsodParameters { get; init; } = "";
        public string BsodDumpPath { get; init; } = "";
        public string BsodInfoUrl { get; init; } = "";

        public bool HasBsodDetails => BsodTitle.Length > 0;
        public bool HasBsodExplanation => BsodCause.Length > 0;
        public bool HasBsodParameters => BsodParameters.Length > 0;
        public bool HasBsodDumpPath => BsodDumpPath.Length > 0;
    }

    /// <summary>
    /// ViewModel вкладки «Диагностика». Логика перенесена из code-behind при
    /// MVVM-миграции (2026-08-26, восьмая вкладка после Debloater/History/About/
    /// Activation/Network/Office/Installed) без изменения поведения.
    /// Разбит на partial-файлы по образцу OfficeViewModel.*/InstalledViewModel.*.
    /// </summary>
    public sealed partial class DiagnosticsViewModel : ViewModelBase
    {
        public event Action? GoToWindowsUpdate;

        // ── Информация о системе / логи ─────────────────────────────────────────

        private string _osVersionText = "Загрузка...";
        public string OSVersionText { get => _osVersionText; private set => SetField(ref _osVersionText, value); }

        private string _processorText = "Загрузка...";
        public string ProcessorText { get => _processorText; private set => SetField(ref _processorText, value); }

        private string _ramText = "Загрузка...";
        public string RAMText { get => _ramText; private set => SetField(ref _ramText, value); }

        private string _appVersionText = "";
        public string AppVersionText { get => _appVersionText; private set => SetField(ref _appVersionText, value); }

        private string _latestLogText = "Нажмите «Последний лог» для просмотра...";
        public string LatestLogText { get => _latestLogText; private set => SetField(ref _latestLogText, value); }

        // ── Статус-бейдж ─────────────────────────────────────────────────────────

        private string _healthBadgeText = "Диагностика ещё не запускалась";
        public string HealthBadgeText { get => _healthBadgeText; private set => SetField(ref _healthBadgeText, value); }

        // Что именно нашлось — под бейджем, по строке на раздел. Пусто, пока находок нет.
        private string _healthFindingsText = "";
        public string HealthFindingsText { get => _healthFindingsText; private set => SetField(ref _healthFindingsText, value); }

        // Тот же приём, что у ActivationViewModel.*StatusBrush: хранится ключ темы,
        // цвет вычисляется в геттере. Бейдж выставляется один раз за запуск
        // диагностики и до следующего запуска не трогается — запомненная кисть
        // пережила бы переключение темы в исходном цвете.
        private string _healthBadgeBrushKey = "TextSecondary";
        public Brush HealthBadgeBrush => BrushResolver.Resolve(_healthBadgeBrushKey);

        private void SetHealthBadgeBrush(string themeKey)
        {
            _healthBadgeBrushKey = themeKey;
            OnPropertyChanged(nameof(HealthBadgeBrush));
        }

        private string _lastRunText = "";
        public string LastRunText { get => _lastRunText; private set => SetField(ref _lastRunText, value); }

        // ── Разделы результатов ──────────────────────────────────────────────────

        private bool _showPlaceholders = true;
        public bool ShowPlaceholders { get => _showPlaceholders; private set => SetField(ref _showPlaceholders, value); }

        private IReadOnlyList<DiagnosticsTextRow> _diskRows = Array.Empty<DiagnosticsTextRow>();
        public IReadOnlyList<DiagnosticsTextRow> DiskRows { get => _diskRows; private set => SetField(ref _diskRows, value); }

        private DiagnosticsTextRow? _rebootStatusRow;
        public DiagnosticsTextRow? RebootStatusRow { get => _rebootStatusRow; private set => SetField(ref _rebootStatusRow, value); }

        private bool _showRebootStatusRow;
        public bool ShowRebootStatusRow { get => _showRebootStatusRow; private set => SetField(ref _showRebootStatusRow, value); }

        private IReadOnlyList<RebootCardInfo> _rebootCards = Array.Empty<RebootCardInfo>();
        public IReadOnlyList<RebootCardInfo> RebootCards { get => _rebootCards; private set => SetField(ref _rebootCards, value); }

        private bool _showDisableFastStartupButton;
        public bool ShowDisableFastStartupButton { get => _showDisableFastStartupButton; private set => SetField(ref _showDisableFastStartupButton, value); }

        private IReadOnlyList<DiagnosticsTextRow> _wuRows = Array.Empty<DiagnosticsTextRow>();
        public IReadOnlyList<DiagnosticsTextRow> WuRows { get => _wuRows; private set => SetField(ref _wuRows, value); }

        private bool _wuButtonsVisible;
        public bool WuButtonsVisible { get => _wuButtonsVisible; private set => SetField(ref _wuButtonsVisible, value); }

        private string _hardwareSummaryText = "Нажмите «Запустить диагностику»";
        public string HardwareSummaryText { get => _hardwareSummaryText; private set => SetField(ref _hardwareSummaryText, value); }

        private string _hardwareRawText = "";
        public string HardwareRawText { get => _hardwareRawText; private set => SetField(ref _hardwareRawText, value); }

        private bool _hardwareRawVisible;
        public bool HardwareRawVisible { get => _hardwareRawVisible; private set => SetField(ref _hardwareRawVisible, value); }

        // ── Turbo Boost ──────────────────────────────────────────────────────────

        private string _turboBoostStatusText = "Текущий режим: определяется...";
        public string TurboBoostStatusText { get => _turboBoostStatusText; private set => SetField(ref _turboBoostStatusText, value); }

        /// <summary>Режимы, которые знает эта Windows; текущий и заводской помечены в подписи.</summary>
        public System.Collections.ObjectModel.ObservableCollection<TurboBoostModeOption> TurboBoostModeOptions { get; } = new();

        private TurboBoostModeOption? _selectedTurboBoostMode;
        public TurboBoostModeOption? SelectedTurboBoostMode
        {
            get => _selectedTurboBoostMode;
            set
            {
                if (!SetField(ref _selectedTurboBoostMode, value)) return;
                OnPropertyChanged(nameof(SelectedTurboBoostDescription));
                ApplyTurboBoostModeCommand.RaiseCanExecuteChanged();
            }
        }

        /// <summary>Пояснение к выбранному в списке режиму.</summary>
        public string SelectedTurboBoostDescription => _selectedTurboBoostMode?.Description ?? string.Empty;

        // ── Busy-флаги команд ────────────────────────────────────────────────────

        private bool _isRunningDiagnostics;
        public bool IsRunningDiagnostics
        {
            get => _isRunningDiagnostics;
            private set { if (SetField(ref _isRunningDiagnostics, value)) RunDiagnosticsCommand.RaiseCanExecuteChanged(); }
        }

        private bool _isClearingWuCache;
        public bool IsClearingWuCache
        {
            get => _isClearingWuCache;
            private set { if (SetField(ref _isClearingWuCache, value)) ClearWuCacheCommand.RaiseCanExecuteChanged(); }
        }

        /// <summary>
        /// Идёт смена режима турбобуста: кнопка «Применить режим» закрыта, пока powercfg
        /// правит схему электропитания. internal set — тем же способом, что у
        /// <c>NetworkViewModel</c>, флаг доступен юнит-тестам.
        /// </summary>
        private bool _isApplyingTurboBoost;
        public bool IsApplyingTurboBoost
        {
            get => _isApplyingTurboBoost;
            internal set
            {
                if (SetField(ref _isApplyingTurboBoost, value))
                {
                    ApplyTurboBoostModeCommand.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// Отключение быстрого запуска — отдельная операция (powercfg /h off),
        /// с турбобустом не пересекается, поэтому и флаг у неё свой.
        /// </summary>
        private bool _isDisablingFastStartup;
        public bool IsDisablingFastStartup
        {
            get => _isDisablingFastStartup;
            internal set { if (SetField(ref _isDisablingFastStartup, value)) DisableFastStartupCommand.RaiseCanExecuteChanged(); }
        }

        // ── Команды ──────────────────────────────────────────────────────────────

        public RelayCommand RunDiagnosticsCommand { get; }
        public RelayCommand CopySystemInfoCommand { get; }
        public RelayCommand OpenLogsCommand { get; }
        public RelayCommand OpenLatestLogCommand { get; }
        public RelayCommand ClearLogsCommand { get; }
        public RelayCommand ApplyTurboBoostModeCommand { get; }
        public RelayCommand ClearWuCacheCommand { get; }
        public RelayCommand OpenWindowsUpdateCommand { get; }
        public RelayCommand CopyFullReportCommand { get; }
        public RelayCommand DisableFastStartupCommand { get; }

        public DiagnosticsViewModel()
        {
            RunDiagnosticsCommand     = RelayCommand.FromAsync(_ => RunDiagnosticsAsync(),    _ => !IsRunningDiagnostics);
            CopySystemInfoCommand     = new RelayCommand(_ => CopySystemInfo());
            OpenLogsCommand           = new RelayCommand(_ => OpenLogs());
            OpenLatestLogCommand      = new RelayCommand(_ => OpenLatestLog());
            ClearLogsCommand          = new RelayCommand(_ => ClearLogs());
            ApplyTurboBoostModeCommand = RelayCommand.FromAsync(_ => RunApplyTurboBoostModeAsync(),
                _ => !IsApplyingTurboBoost && SelectedTurboBoostMode != null);
            ClearWuCacheCommand       = RelayCommand.FromAsync(_ => RunClearWuCacheAsync(),    _ => !IsClearingWuCache);
            OpenWindowsUpdateCommand  = new RelayCommand(_ => GoToWindowsUpdate?.Invoke());
            CopyFullReportCommand     = new RelayCommand(_ => CopyFullReport());
            DisableFastStartupCommand = RelayCommand.FromAsync(_ => RunDisableFastStartupAsync(), _ => !IsDisablingFastStartup);
            InitSensorCommands();
            InitHardwareHealthCommands();

            // Результаты диагностики держат ключи темы, но перечитать их должен
            // кто-то извне. Отписки нет: экземпляр ViewModel вкладки один на весь
            // сеанс приложения.
            ThemeService.ThemeChanged += RefreshThemeBrushes;
        }

        /// <summary>
        /// Перечитать все кисти вкладки после смены темы: бейдж состояния и цвета
        /// строк дисков, ошибок Windows Update и истории перезагрузок. Ни одна из
        /// них не биндится на <c>DynamicResource</c> — это разовые снимки ресурса,
        /// поэтому без явного уведомления отчёт последней диагностики оставался в
        /// цветах темы, активной на момент её запуска.
        /// </summary>
        private void RefreshThemeBrushes()
        {
            OnPropertyChanged(nameof(HealthBadgeBrush));
            foreach (DiagnosticsTextRow row in DiskRows) row.RefreshThemeBrushes();
            foreach (DiagnosticsTextRow row in WuRows) row.RefreshThemeBrushes();
            RebootStatusRow?.RefreshThemeBrushes();
            RefreshWin11Brushes();
        }

        public async Task InitializeAsync()
        {
            await LoadSystemInfoAsync();
            await RefreshTurboBoostStatusAsync();
        }
    }
}
