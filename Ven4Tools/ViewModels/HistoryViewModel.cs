using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    /// <summary>
    /// Вкладка «История» — поиск, фильтры, флаг сохранения истории, очистка,
    /// переустановка. Перенесено из code-behind при MVVM-миграции клиента
    /// (2026-08-24, вторая вкладка после пилота DebloaterTab). Поведение не
    /// менялось, кроме <see cref="IsReinstalling"/>.
    /// </summary>
    public sealed class HistoryViewModel : ViewModelBase
    {
        private List<HistoryEntry> _allEntries = new();

        private string _searchText = "";
        public string SearchText
        {
            get => _searchText;
            set { if (SetField(ref _searchText, value)) ApplyFilter(); }
        }

        private bool _successOnly;
        public bool SuccessOnly
        {
            get => _successOnly;
            set { if (SetField(ref _successOnly, value)) ApplyFilter(); }
        }

        private bool _failOnly;
        public bool FailOnly
        {
            get => _failOnly;
            set { if (SetField(ref _failOnly, value)) ApplyFilter(); }
        }

        private List<HistoryEntry> _filteredEntries = new();
        public List<HistoryEntry> FilteredEntries
        {
            get => _filteredEntries;
            private set => SetField(ref _filteredEntries, value);
        }

        public string HistoryCount => FilteredEntries.Count.ToString();

        /// <summary>
        /// Флаг приватности: отключить запись истории можно было раньше только
        /// правкой profile.json руками. Управление вынесено туда, где история и
        /// показывается (не новая логика — перенос из HistoryTab.xaml.cs).
        /// </summary>
        public bool SaveHistory
        {
            get => ProfileService.Current.SaveInstallHistory;
            set
            {
                if (ProfileService.Current.SaveInstallHistory == value) return;
                ProfileService.Current.SaveInstallHistory = value;
                ProfileService.Save();
                AppLogger.Write(value
                    ? "[История] Запись истории установок включена"
                    : "[История] Запись истории установок отключена");
                OnPropertyChanged();
            }
        }

        // Согласованное отступление от 1:1 (см. спек): раньше блокировалась только
        // нажатая кнопка «Переустановить», теперь — все, пока идёт одна операция.
        // InstallSemaphore и так сериализует установки — это чуть строже старого
        // поведения, а не слабее.
        private bool _isReinstalling;
        public bool IsReinstalling
        {
            get => _isReinstalling;
            private set { if (SetField(ref _isReinstalling, value)) ReinstallCommand.RaiseCanExecuteChanged(); }
        }

        public RelayCommand ClearHistoryCommand { get; }
        public RelayCommand ReinstallCommand { get; }

        public HistoryViewModel()
        {
            ClearHistoryCommand = RelayCommand.FromAsync(async _ => await ClearHistoryAsync());
            ReinstallCommand = RelayCommand.FromAsync(
                async param => await ReinstallAsync(param as HistoryEntry),
                _ => !IsReinstalling);
        }

        public sealed record Session(string Id, string Label);
        public List<Session> Sessions { get; private set; } = new();
        private string _sessionFilter = "";
        public string SessionFilter
        {
            get => _sessionFilter;
            set { if (value != null && SetField(ref _sessionFilter, value)) ApplyFilter(); }
        }

        internal static List<Session> GroupSessions(IEnumerable<HistoryEntry> history)
        {
            var sessions = new List<Session> { new("", Tr("Все сеансы")) };
            foreach (var group in history.Where(x => !string.IsNullOrEmpty(x.SessionId)).GroupBy(x => x.SessionId))
            {
                var last = group.Max(x => x.InstalledAt);
                sessions.Add(new(group.Key!, $"{last:dd.MM.yyyy HH:mm:ss}   ·   ✓ {group.Count(x => x.Success)}   ·   × {group.Count(x => !x.Success)}"));
            }
            return sessions;
        }

        public async Task RefreshAsync()
        {
            _allEntries = await InstallHistoryService.Instance.GetHistoryAsync();
            Sessions = GroupSessions(_allEntries);
            if (!Sessions.Any(x => x.Id == _sessionFilter)) _sessionFilter = "";
            OnPropertyChanged(nameof(Sessions));
            OnPropertyChanged(nameof(SessionFilter));
            ApplyFilter();
        }

        /// <summary>
        /// Чистая функция фильтрации, вынесенная из <see cref="ApplyFilter"/>.
        /// Смысл выноса — дать юнит-тестам шов для проверки самого предиката на
        /// реальных записях: набор истории попадает во ViewModel только через
        /// InstallHistoryService, и без этого метода тесты фильтра проверяли лишь
        /// отсутствие исключения на пустом списке. Семантика не менялась: поиск по
        /// подстроке в названии ИЛИ категории без учёта регистра, а два
        /// одновременно включённых переключателя означают «показать всё».
        /// </summary>
        internal static List<HistoryEntry> Filter(IEnumerable<HistoryEntry> source,
            string query, bool successOnly, bool failOnly)
        {
            string q = query.Trim();
            var filtered = source;

            if (!string.IsNullOrEmpty(q))
                // «?? ""»: запись истории с "category": null (старый или правленный руками
                // файл) роняла поиск NullReferenceException на каждом символе.
                filtered = filtered.Where(e => (e.AppName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                                            || (e.Category ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));

            if (successOnly && !failOnly) filtered = filtered.Where(e => e.Success);
            if (failOnly && !successOnly) filtered = filtered.Where(e => !e.Success);

            return filtered.ToList();
        }

        private void ApplyFilter()
        {
            FilteredEntries = Filter(_allEntries.Where(x => SessionFilter == "" || x.SessionId == SessionFilter),
                SearchText, SuccessOnly, FailOnly);
            OnPropertyChanged(nameof(HistoryCount));
        }

        private async Task ClearHistoryAsync()
        {
            var r = MessageBox.Show("Очистить всю историю установок?",
                "Очистка", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
            await InstallHistoryService.Instance.ClearAsync();
            await RefreshAsync();
        }

        private async Task ReinstallAsync(HistoryEntry? entry)
        {
            if (entry == null) return;

            // Проверяем занятость общего семафора установки ДО любых UI-мутаций —
            // семафор общий с каталогом и Windows Update.
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            var appInfo = InstallableApps.Find(entry.AppId);
            if (appInfo == null)
            {
                MessageBox.Show($"Приложение «{entry.AppName}» не найдено в текущем каталоге.",
                    "Не найдено", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsReinstalling = true;
            string? blocked = null;
            try { blocked = await InstallableApps.BlockedReasonAsync(appInfo); }
            catch (Exception ex) { AppLogger.Write(ex, "HistoryViewModel.Availability"); }
            finally { IsReinstalling = false; }
            if (blocked != null)
            {
                AppLogger.Write($"⚠ {entry.AppName}: {blocked}");
                MessageBox.Show($"«{entry.AppName}»: {blocked}", "Недоступно", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // Пока шла проверка, могла начаться другая установка.
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            AppLogger.Write($"🔄 Переустановка: {entry.AppName}...");

            // В журнал — только смена текста статуса: отчёт о ходе приходит на каждый процент
            // загрузки, и сотня одинаковых «📥 Скачивание...» затирала журнал ротацией.
            string? lastStatus = null;
            var progress = new Progress<AppInstallProgress>(p =>
            {
                if (p.Status == lastStatus) return;
                lastStatus = p.Status;
                AppLogger.Write($"  {p.Status}");
            });

            IsReinstalling = true;
            await InstallationService.InstallSemaphore.WaitAsync();
            try
            {
                using var installer = new InstallationService();
                using var cts = new CancellationTokenSource();
                var result = await installer.InstallAppAsync(
                    appInfo, new[] { "winget", "msstore" }, cts.Token, progress,
                    // Системный диск, а не жёсткое "C:\\": при Windows на другом диске
                    // "C:\\" считался «несистемным» и добавлял --location.
                    Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", null, Views.UiGuards.ConfirmPackageManagerInstallAsync);

                AppLogger.Write(result.Success
                    ? $"✅ {entry.AppName}: {result.Message}"
                    : $"❌ {entry.AppName}: {result.Message}");
                InstallNotice.Show(entry.AppName, result.Success, result.Message);
            }
            catch (OperationCanceledException)
            {
                // InstallAppAsync гасит обычные ошибки и возвращает (false, сообщение),
                // но отмену пробрасывает наружу намеренно. Сюда же попадает таймаут
                // HttpClient при прямой загрузке (TaskCanceledException).
                AppLogger.Write($"⏹️ Переустановка {entry.AppName} прервана");
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка переустановки {entry.AppName}: {ex.Message}");
            }
            finally
            {
                InstallationService.InstallSemaphore.Release();
                IsReinstalling = false;
            }
        }
    }
}
