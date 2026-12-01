using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Collections.Generic;
using Ven4Tools.Helpers;
using Ven4Tools.Services;
using Ven4Tools.Services.WindowsUpdate;
using Ven4Tools.Views;

namespace Ven4Tools.ViewModels
{
    /// <summary>
    /// ViewModel вкладки «Обновления Windows». Логика перенесена из code-behind при
    /// MVVM-миграции (2026-08-26, десятая вкладка после Debloater/History/About/
    /// Activation/Network/Office/Installed/Diagnostics/System) без изменения
    /// поведения.
    /// </summary>
    public sealed partial class WindowsUpdateViewModel : ViewModelBase
    {
        /// <summary>Окно-владелец для EulaConfirmWindow/WindowsUpdateResultWindow.</summary>
        public Func<Window?>? OwnerWindowProvider { get; set; }

        /// <summary>
        /// Запрос на переход к вкладке «Диагностика». Сама вкладка обновлений про
        /// навигацию не знает — переключением занимается MainWindow, как это уже
        /// сделано у OfficeTab.GoToActivation/DiagnosticsTab.GoToWindowsUpdate.
        /// </summary>
        public event Action? GoToDiagnostics;

        private readonly WindowsUpdateService _service;
        private CancellationTokenSource? _searchCts;

        public RelayCommand CheckCommand { get; }
        public RelayCommand InstallCommand { get; }
        public RelayCommand ToggleCategoryCommand { get; }
        public RelayCommand OpenDiagnosticsCommand { get; }

        public WindowsUpdateViewModel() : this(new WindowsUpdateService())
        {
        }

        // internal — seam для юнит-тестов: сервис поверх FakeWindowsUpdateSource
        // вместо реального COM API Windows Update. driverPolicy — тоже seam: в тестах
        // политика драйверов работает с поддельным реестром.
        internal WindowsUpdateViewModel(WindowsUpdateService service, WindowsUpdateDriverPolicy? driverPolicy = null)
        {
            _service = service;
            _driverPolicy = driverPolicy ?? WindowsUpdateDriverPolicy.Default;
            CheckCommand = RelayCommand.FromAsync(_ => RunSearchAsync(), _ => !IsSearching && !IsInstalling && !IsHiding && !_isResettingWu);
            InstallCommand = RelayCommand.FromAsync(_ => RunInstallAsync());
            ToggleCategoryCommand = new RelayCommand(p => ToggleCategory(p as WindowsUpdateCategoryNode));
            OpenDiagnosticsCommand = new RelayCommand(_ => GoToDiagnostics?.Invoke());
            InitHiddenCommands();
            InitDriverCommands();
            InitComponentCommands();
            InitRepairCommands();
        }

        // ── Подразделы вкладки ───────────────────────────────────────────────────
        // 0 — «Обновления», 1 — «Скрытые», 2 — «Драйверы и компоненты», 3 — «Ремонт».
        // Разделы, которым нужен медленный запрос (поиск скрытых, DISM), загружаются
        // при первом открытии, а не вместе с вкладкой.
        public const int SectionUpdates = 0;
        public const int SectionHidden = 1;
        public const int SectionComponents = 2;
        public const int SectionRepair = 3;

        private int _selectedSectionIndex;
        public int SelectedSectionIndex
        {
            get => _selectedSectionIndex;
            set
            {
                if (!SetField(ref _selectedSectionIndex, value)) return;
                OnSectionShown(value);
            }
        }

        private void OnSectionShown(int section)
        {
            switch (section)
            {
                case SectionHidden: OnHiddenSectionShown(); break;
                case SectionComponents: OnComponentsSectionShown(); break;
            }
        }

        // ── Свойства ─────────────────────────────────────────────────────────────

        private string _lastCheckedText = "Обновления ещё не проверялись";
        public string LastCheckedText { get => _lastCheckedText; private set => SetField(ref _lastCheckedText, value); }

        private string _statusText = "";
        public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }

        private IReadOnlyList<WindowsUpdateCategoryNode> _tree = Array.Empty<WindowsUpdateCategoryNode>();
        public IReadOnlyList<WindowsUpdateCategoryNode> Tree { get => _tree; private set => SetField(ref _tree, value); }

        // Дефолт true — в оригинальном XAML у pnlUpdatesEmpty нет атрибута Visibility,
        // то есть подсказка видна сразу поверх пустого дерева, пока не начался первый
        // поиск (RunSearchAsync явно скрывает её первой строкой, как и оригинал делал
        // через pnlUpdatesEmpty.Visibility = Collapsed). Без этого дефолта сценарий
        // ParanoidMode (InitializeAsync выходит раньше RunSearchAsync) оставлял бы
        // пользователя перед пустым прямоугольником без объясняющей подсказки.
        private bool _showEmptyState = true;
        public bool ShowEmptyState { get => _showEmptyState; private set => SetField(ref _showEmptyState, value); }

        private string _emptyStateTitle = "Список обновлений пуст";
        public string EmptyStateTitle { get => _emptyStateTitle; private set => SetField(ref _emptyStateTitle, value); }

        private string _emptyStateSubtitle = "Нажмите «Проверить обновления», чтобы начать проверку";
        public string EmptyStateSubtitle { get => _emptyStateSubtitle; private set => SetField(ref _emptyStateSubtitle, value); }

        private bool _showOpenDiagnosticsButton;
        public bool ShowOpenDiagnosticsButton { get => _showOpenDiagnosticsButton; private set => SetField(ref _showOpenDiagnosticsButton, value); }

        private string _selectionSummaryText = "Выбрано: 0 патчей, 0 МБ";
        public string SelectionSummaryText { get => _selectionSummaryText; private set => SetField(ref _selectionSummaryText, value); }

        private bool _isInstallEnabled;
        public bool IsInstallEnabled { get => _isInstallEnabled; private set => SetField(ref _isInstallEnabled, value); }

        private bool _isSearching;
        public bool IsSearching
        {
            get => _isSearching;
            private set { if (SetField(ref _isSearching, value)) { CheckCommand.RaiseCanExecuteChanged(); OnPropertyChanged(nameof(ResetWindowsUpdateBlockedReason)); } }
        }

        private bool _isInstalling;
        public bool IsInstalling
        {
            get => _isInstalling;
            private set { if (SetField(ref _isInstalling, value)) CheckCommand.RaiseCanExecuteChanged(); }
        }

        // ── Первый запуск / поиск обновлений ────────────────────────────────────

        public async Task InitializeAsync()
        {
            // Политика драйверов — локальное чтение реестра, сеть не трогает: читается
            // и в параноидальном режиме.
            RefreshDriverPolicyState();

            if (ProfileService.Current.WindowsUpdateMode == "NotSet")
            {
                // Модального вопроса при первом открытии вкладки нет намеренно: режим
                // переключается в «Настройки → 🛡️ Обновления Windows» (SystemTab), тем же
                // способом, что и «Область каталога». Модалка на входе — разовая фрикция
                // в момент, когда пользователь пришёл за другим, и разницу между режимами
                // ему объяснять негде; выпадающий список в настройках доступен всегда и
                // виден рядом с остальными переключателями поведения.
                // Дефолт — консервативный: без явного выбора клиент ничего не качает
                // заранее (курс на отсутствие незапрошенного сетевого трафика).
                ProfileService.Current.WindowsUpdateMode = "NotifyOnly";
                ProfileService.Save();
            }

            // Автопроверка при первом открытии вкладки — исходящий запрос к серверам
            // Microsoft без явного действия пользователя, ровно то, что параноидальный
            // режим обещает блокировать. Ручная кнопка «Проверить» НЕ гейтится —
            // пользователь сам инициирует запрос, и вкладка «Windows Update» в тексте
            // параноидального режима не заявлена как полностью заблокированная.
            if (OfflineService.IsOffline)
            {
                StatusText = "Автопроверка отключена (офлайн-режим). Нажмите «Проверить обновления» вручную.";
                return;
            }
            if (ProfileService.Current.ParanoidMode)
            {
                StatusText = "Автопроверка отключена (параноидальный режим). Нажмите «Проверить обновления» вручную.";
                AppLogger.Write("[WindowsUpdate] Автопроверка при открытии вкладки пропущена: параноидальный режим");
                return;
            }

            await RunSearchAsync();
        }

        // internal — вызывается из юнит-тестов напрямую (CheckCommand не даёт дождаться задачи).
        internal async Task RunSearchAsync()
        {
            // Cancel + Dispose предыдущего токена — раньше он только отменялся, а сам
            // объект не освобождался: каждая проверка обновлений (кнопка «Проверить»
            // плюс автопроверка при открытии вкладки) оставляла после себя
            // неосвобождённый CancellationTokenSource. Тот же фикс уже сделан в
            // CatalogViewModel.SearchText — сюда он не доехал.
            var previousSearch = _searchCts;
            previousSearch?.Cancel();
            previousSearch?.Dispose();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            IsSearching = true;
            StatusText = "⏳ Проверка обновлений...";
            Tree = Array.Empty<WindowsUpdateCategoryNode>();
            // Иначе после неудачного поиска оставалось «Выбрано: 3», а «Установить» не делала ничего.
            UpdateSelectionSummary();
            IsHideEnabled = false;
            // Идёт проверка — это не «пусто», а «загрузка»; не показываем пустое
            // состояние поверх дерева, пока не появится финальный результат.
            ShowEmptyState = false;

            // Запуск службы — тоже внутри try: сбой ServiceController иначе оставлял
            // IsSearching = true (см. общий catch ниже).
            try
            {
                if (!_service.IsServiceRunning())
                {
                    // wuauserv в Windows запускается по требованию и в простое обычно
                    // остановлена — это штатное состояние, а не неисправность. Раньше здесь
                    // спрашивали «Запустить службу?», и вопрос всплывал почти при каждом
                    // открытии вкладки. Пользователь сам пришёл проверить обновления, поэтому
                    // служба запускается молча; сообщение — только если запустить её не
                    // удалось (например, тип запуска «Отключена» после твиков «Очистки»).
                    // Через Task.Run: TryStartService ждёт запуска службы до 30 секунд
                    // (ServiceController.WaitForStatus), на UI-потоке это полностью
                    // замороженное окно «не отвечает». Сам поиск обновлений уводится в пул
                    // тем же способом (WindowsUpdateComSource.SearchAsync).
                    bool started = await Task.Run(_service.TryStartService);
                    // Служба именно отключена (тип запуска «Отключена») — раньше вкладка
                    // только объясняла, что её нужно включить, и отправляла в services.msc.
                    // Предлагаем сделать это здесь же; без согласия ничего не меняем.
                    if (!started && await Task.Run(_service.IsServiceDisabled))
                    {
                        var answer = MessageBox.Show(
                            "Служба Windows Update отключена, поэтому проверить обновления нельзя.\n\n" +
                            "Включить её (тип запуска «Вручную») и продолжить?",
                            "Служба Windows Update", MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (ct.IsCancellationRequested) return;
                        if (answer == MessageBoxResult.Yes)
                        {
                            started = await Task.Run(() => _service.TryEnableService() && _service.TryStartService());
                            if (started)
                                AppLogger.Write("[WindowsUpdate] Служба wuauserv была отключена — включена (тип запуска «Вручную») по запросу пользователя");
                        }
                    }
                    if (!started)
                    {
                        StatusText = "❌ Не удалось запустить службу Windows Update — возможно, она отключена.";
                        IsSearching = false;
                        ShowEmptyStateInfo("Служба Windows Update недоступна",
                            "Включите службу (тип запуска «Вручную» или «Автоматически») и нажмите «Проверить обновления»");
                        return;
                    }
                    AppLogger.Write("[WindowsUpdate] Служба wuauserv была остановлена — запущена для проверки обновлений");
                }

                var result = await _service.SearchAsync(ct);
                if (ct.IsCancellationRequested) return;

                IsSearching = false;
                LastCheckedText = $"Последняя проверка: {DateTime.Now:dd.MM.yyyy HH:mm}";

                if (!result.Success)
                {
                    StatusText = $"❌ {result.ErrorMessage}";
                    ShowEmptyStateInfo("Не удалось получить список обновлений",
                        "Подробности — в сообщении выше");
                    return;
                }

                // Значок-счётчик в боковой панели — тем же числом, что видит пользователь.
                WindowsUpdateBackgroundService.ReportSearchResult(result.Items.Count);
                // Найденный список — основа для скрытия: скрытые патчи убираются из
                // дерева на месте, без повторного (долгого) поиска.
                _foundItems = result.Items.ToList();
                _hasSearchResult = true;

                if (result.Items.Count == 0)
                {
                    StatusText = "✅ Обновлений не найдено — система актуальна.";
                    AppLogger.Write("🛡️ Windows Update: обновлений не найдено");
                    UpdateSelectionSummary();
                    ShowEmptyStateInfo("Обновлений нет", "Система полностью обновлена", offerDiagnostics: false);
                    return;
                }

                // Отдельно называем уже скачанные: в режиме «Уведомлять и скачивать в
                // фоне» это главный видимый признак, что режим отработал — установка
                // таких патчей стартует сразу, размер из сети повторно не тянется.
                // Windows и сам мог скачать часть патчей по своему расписанию, поэтому
                // строка появляется независимо от выбранного режима.
                int downloadedCount = result.Items.Count(i => i.IsDownloaded);
                StatusText = downloadedCount > 0
                    ? $"Найдено патчей: {result.Items.Count} (из них {downloadedCount} уже скачано и готово к установке)"
                    : $"Найдено патчей: {result.Items.Count}";
                AppLogger.Write($"🛡️ Windows Update: найдено патчей — {result.Items.Count}, из них скачано — {downloadedCount}");
                SetTree(WindowsUpdateCategoryTreeBuilder.Build(result.Items));
                UpdateSelectionSummary();
            }
            catch (OperationCanceledException)
            {
                // Поиск был вытеснен новым запросом — просто выходим,
                // новый поиск позаботится об обновлении UI.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Без этого IsSearching оставался true: «Проверить обновления» гасла до
                // перезапуска клиента (FromAsync только пишет исключение в журнал).
                AppLogger.Write(ex, "WindowsUpdateViewModel.RunSearchAsync");
                IsSearching = false;
                StatusText = $"❌ {ex.Message}";
                ShowEmptyStateInfo("Не удалось получить список обновлений",
                    "Подробности — в сообщении выше");
            }
        }

        /// <summary>
        /// Показывает подсказку вместо пустого дерева обновлений. Вызывается на всех
        /// терминальных состояниях, где реальный список патчей не построен (служба
        /// недоступна / ошибка / всё установлено).
        /// </summary>
        /// <param name="offerDiagnostics">
        /// Показать ли кнопку перехода к «Диагностике». По умолчанию — да: пустой список
        /// после неудачной проверки почти всегда означает проблему, причины которой видны
        /// в журнале ошибок Windows Update. false — для исправной системы («Обновлений нет»).
        /// </param>
        private void ShowEmptyStateInfo(string title, string subtitle, bool offerDiagnostics = true)
        {
            EmptyStateTitle = title;
            EmptyStateSubtitle = subtitle;
            ShowOpenDiagnosticsButton = offerDiagnostics;
            ShowEmptyState = true;
        }

        /// <summary>
        /// Заменяет дерево целиком и подписывается на изменение IsChecked каждого патча —
        /// замена ручной синхронизации categoryCheck.IsChecked = category.IsChecked из
        /// оригинального обработчика клика по патчу. Старые подписки не отписываются явно:
        /// дерево заменяется целиком (как и оригинал перестраивал весь TreeView.Items),
        /// старые узлы становятся мусором вместе со своими подписчиками. internal — seam
        /// для юнит-тестов (реальный вызов только из успешной ветки RunSearchAsync).
        /// </summary>
        internal void SetTree(IReadOnlyList<WindowsUpdateCategoryNode> tree)
        {
            foreach (var category in tree)
            {
                foreach (var item in category.Items)
                {
                    item.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName != nameof(WindowsUpdateItemNode.IsChecked)) return;
                        WindowsUpdateCategoryTreeBuilder.RecalculateCategoryState(category);
                        UpdateSelectionSummary();
                    };
                }
            }
            Tree = tree;
        }

        private void UpdateSelectionSummary()
        {
            var selectedIds = WindowsUpdateCategoryTreeBuilder.GetSelectedUpdateIds(Tree);
            long totalBytes = WindowsUpdateCategoryTreeBuilder.GetSelectedTotalSizeBytes(Tree);
            SelectionSummaryText = $"Выбрано: {selectedIds.Count} патчей, {SizeFormatter.BytesToMB(totalBytes)}";
            // Пока идёт DISM/SFC/сброс Центра обновления, патчи не ставятся: сброс
            // останавливает службы обновления, а DISM работает с тем же хранилищем компонентов.
            // Чужую занятость (установка программ, фоновое скачивание) здесь не смотрим: кнопка
            // гасла без причины и сама не включалась. Причину называет сервис при нажатии.
            IsInstallEnabled = selectedIds.Count > 0 && !IsInstalling && !IsSystemTaskRunning && !IsHiding;
            IsHideEnabled = selectedIds.Count > 0 && !IsInstalling && !IsHiding && !IsSearching;
        }

        // ── Дерево категорий ─────────────────────────────────────────────────────

        /// <summary>
        /// Клик по чекбоксу категории. Тот же итог, что и в оригинальном обработчике
        /// (categoryCheck.IsChecked == true после встроенного цикла ToggleButton для
        /// IsThreeState), выраженный как чистая функция состояния ДО клика:
        /// снятая категория (false) при клике полностью выбирается; любая другая
        /// (true или частично null) — полностью снимается. См. спеку за разбором цикла.
        /// </summary>
        private void ToggleCategory(WindowsUpdateCategoryNode? category)
        {
            if (category == null) return;
            bool newState = category.IsChecked == false;
            WindowsUpdateCategoryTreeBuilder.ApplyCategoryCheck(category, newState);
        }

        // ── Установка ────────────────────────────────────────────────────────────

        private async Task RunInstallAsync()
        {
            if (IsInstalling) return;

            var selectedIds = WindowsUpdateCategoryTreeBuilder.GetSelectedUpdateIds(Tree);
            if (selectedIds.Count == 0) return;

            var eulaItems = WindowsUpdateCategoryTreeBuilder.GetItemsNeedingEula(Tree);
            long totalBytes = WindowsUpdateCategoryTreeBuilder.GetSelectedTotalSizeBytes(Tree);

            bool confirmed;
            if (eulaItems.Count > 0)
            {
                // EULA нескольких патчей может быть длинным — показываем в отдельном окне
                // с прокруткой (раньше склеивалось в один MessageBox и обрезалось по высоте).
                string header = $"Установить {selectedIds.Count} патчей ({SizeFormatter.BytesToMB(totalBytes)})?\n" +
                                "Может потребоваться перезагрузка после установки.";
                string eulaText = string.Join("\n\n----------------------------------------\n\n",
                    eulaItems.Select(i => $"{i.Title}:\n\n{i.EulaText}"));
                var dialog = new EulaConfirmWindow(header, eulaText) { Owner = OwnerWindowProvider?.Invoke() };
                confirmed = dialog.ShowDialog() == true;
            }
            else
            {
                string confirmText = $"Установить {selectedIds.Count} патчей ({SizeFormatter.BytesToMB(totalBytes)})?\n\n" +
                                      "Может потребоваться перезагрузка после установки.";
                confirmed = MessageBox.Show(confirmText, "Подтверждение установки",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            }
            if (!confirmed) return;

            IsInstalling = true;
            IsInstallEnabled = false;
            IsHideEnabled = false;
            var progress = new Progress<WindowsUpdateProgress>(p =>
            {
                StatusText = $"{p.Phase}: {p.CurrentTitle} ({p.CompletedCount}/{p.TotalCount}, {p.PercentComplete}%)";
            });

            WindowsUpdateInstallOutcome outcome;
            try
            {
                outcome = await _service.InstallSelectedAsync(selectedIds, progress, CancellationToken.None);
            }
            catch
            {
                // Без сброса флага исключение (сбой COM) навсегда гасило «Проверить» и
                // «Установить» до перезапуска клиента.
                IsInstalling = false;
                UpdateSelectionSummary();
                throw;
            }

            IsInstalling = false;
            if (!outcome.Success && outcome.Items.Count == 0)
            {
                // Отказ ещё до старта (занято/reboot-pending/пусто) — есть только общее сообщение.
                MessageBox.Show(outcome.ErrorMessage, "Установка не выполнена",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                UpdateSelectionSummary();
                return;
            }

            var resultWindow = new WindowsUpdateResultWindow(outcome) { Owner = OwnerWindowProvider?.Invoke() };
            resultWindow.ShowDialog();

            // После установки — обновить список (успешно поставленные больше не должны показываться).
            await RunSearchAsync();
        }
    }
}
