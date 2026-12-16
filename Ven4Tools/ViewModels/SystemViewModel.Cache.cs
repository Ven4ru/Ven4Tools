using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class SystemViewModel
    {
        // Единый HttpClient для скачивания установщиков в кэш — переиспользуется,
        // чтобы не плодить сокеты (socket exhaustion) при каждом запуске загрузки.
        private static readonly HttpClient _httpClient = CreateCacheHttpClient();

        private static HttpClient CreateCacheHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            client.DefaultRequestHeaders.Add("User-Agent", "Ven4Tools");
            return client;
        }

        private CancellationTokenSource? _cacheCts;
        private List<CacheAppItem> _cacheAppItems = new();

        private string _cacheStatsText = "Кэш пуст";
        public string CacheStatsText { get => _cacheStatsText; private set => SetField(ref _cacheStatsText, value); }

        private IReadOnlyList<CacheAppItem> _filteredCacheApps = Array.Empty<CacheAppItem>();
        public IReadOnlyList<CacheAppItem> FilteredCacheApps { get => _filteredCacheApps; private set => SetField(ref _filteredCacheApps, value); }

        private string _cacheAppFilterText = "";
        public string CacheAppFilterText
        {
            get => _cacheAppFilterText;
            set
            {
                if (_cacheAppFilterText == value) return;
                SetField(ref _cacheAppFilterText, value);
                ApplyCacheAppFilter();
            }
        }

        private void ApplyCacheAppFilter()
        {
            string q = CacheAppFilterText.Trim().ToLowerInvariant();
            FilteredCacheApps = string.IsNullOrEmpty(q)
                ? _cacheAppItems
                : _cacheAppItems.Where(a => a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // ── Переносной набор ─────────────────────────────────────────────────────

        private string _offlineKitStatusText =
            "Сначала скачайте нужные программы в кэш (папку кэша можно выбрать прямо на флешке), затем сделайте набор переносным.";
        public string OfflineKitStatusText { get => _offlineKitStatusText; private set => SetField(ref _offlineKitStatusText, value); }

        private bool _buildingKit;
        private RelayCommand? _buildOfflineKitCommand;
        public RelayCommand BuildOfflineKitCommand => _buildOfflineKitCommand ??=
            RelayCommand.FromAsync(async _ => await BuildOfflineKitAsync(), _ => !_buildingKit && !IsDownloadingToCache);

        private async Task BuildOfflineKitAsync()
        {
            // Флаг — до проверки контрольных сумм: она идёт секундами, и повторное
            // нажатие в это время запускало вторую сборку в ту же папку.
            if (_buildingKit) return;
            _buildingKit = true;
            BuildOfflineKitCommand.RaiseCanExecuteChanged();
            try { await BuildOfflineKitCoreAsync(); }
            finally
            {
                _buildingKit = false;
                BuildOfflineKitCommand.RaiseCanExecuteChanged();
            }
        }

        private async Task BuildOfflineKitCoreAsync()
        {
            var chosen = _cacheAppItems.Where(a => a.IsSelected).ToList();
            var candidates = chosen.Count > 0 ? chosen : _cacheAppItems.Where(a => OfflineService.HasCachedInstaller(a.Id)).ToList();
            if (candidates.Count == 0)
            {
                OfflineKitStatusText = "❌ В кэше нет ни одного установщика. Отметьте программы и нажмите «Скачать выбранные в кэш».";
                return;
            }

            // Установщик мог быть скачан по прежней версии каталога: на другом компьютере
            // он не прошёл бы проверку, а взять его заново без сети негде. Поэтому в набор
            // идут только те, чья контрольная сумма сходится с каталогом прямо сейчас.
            OfflineKitStatusText = "⏳ Проверка установщиков…";
            var cached = new List<string>();
            var stale = new List<string>();
            foreach (var item in candidates)
            {
                if (await IsCachedInstallerCurrentAsync(item)) cached.Add(item.Id);
                else stale.Add(item.DisplayName);
            }
            if (cached.Count == 0)
            {
                OfflineKitStatusText = "❌ Для этих программ нет проверенных установщиков. Скачайте их в кэш заново.";
                return;
            }

            string kitRoot = OfflineService.CacheBasePath;
            string plan;
            long clientBytes = 0;
            try
            {
                plan = await Task.Run(() =>
                {
                    long size = cached.Sum(id => new System.IO.FileInfo(OfflineService.GetCachedInstallerPath(id)!).Length);
                    clientBytes = OfflineKitBuilder.ClientBytes(AppContext.BaseDirectory, System.IO.Path.Combine(kitRoot, OfflineKitBuilder.ClientFolderName));
                    string free = "";
                    var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(kitRoot));
                    if (root is { Length: 3 })
                        free = $"Свободно на носителе {new System.IO.DriveInfo(root).AvailableFreeSpace / 1048576:N0} МБ\n";
                    return $"Проверенные установщики занимают {size / 1048576:N0} МБ\n" + free;
                });
            }
            catch (Exception ex)
            {
                OfflineKitStatusText = "Проверьте доступность кэша. " + ex.Message;
                return;
            }
            plan += string.Join(", ", candidates.Where(x => cached.Contains(x.Id)).Take(8).Select(x => x.DisplayName));
            if (cached.Count > 8) plan += "…";
            if (stale.Count > 0) plan += $"\nНе прошли проверку ({stale.Count}) — " + string.Join(", ", stale.Take(6));
            OfflineKitStatusText = plan;
            if (MessageBox.Show(
                    $"В папку кэша будут добавлены копия клиента ({(clientBytes + 1048575) / 1048576} МБ), файл ответа и файл запуска.\n\n" +
                    $"Папка: {kitRoot}\nПрограмм в наборе: {cached.Count}\n{plan}\n\nПродолжить?",
                    "Переносной офлайн-набор", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                var progress = new Progress<string>(text => OfflineKitStatusText = "⏳ " + text);
                var result = await Task.Run(() => OfflineKitBuilder.Build(
                    kitRoot, cached, AppContext.BaseDirectory, progress));
                OfflineKitStatusText =
                    $"✅ Набор готов: программ {result.Apps}, клиент {result.ClientBytes / 1024 / 1024} МБ. " +
                    $"На другом компьютере откройте {OfflineKitBuilder.LauncherFileName} из этой папки." +
                    (stale.Count > 0
                        ? $"\n⚠️ Не вошли (нет проверенного установщика в кэше): {string.Join(", ", stale)}."
                        : "");
                AppLogger.Write($"💾 Переносной офлайн-набор собран: программ {result.Apps}, файлов клиента {result.ClientFiles}");
            }
            catch (Exception ex)
            {
                OfflineKitStatusText = $"❌ Набор не собран: {ex.Message}";
                AppLogger.Write($"❌ Переносной офлайн-набор не собран: {ex.Message}");
            }
        }

        private static async Task<bool> IsCachedInstallerCurrentAsync(CacheAppItem item)
        {
            try
            {
                string? path = OfflineService.GetCachedInstallerPath(item.Id);
                if (path == null || string.IsNullOrWhiteSpace(item.Sha256)) return false;
                await using var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
                return await HashHelper.VerifyHashAsync(stream, item.Sha256);
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[Офлайн-набор] Установщик {item.Id} не проверен: {ex.Message}");
                return false;
            }
        }

        private RelayCommand? _openReinstallKitCommand;
        /// <summary>Окно «Перед переустановкой Windows»: драйверы, Wi-Fi и список программ на флешку.</summary>
        public RelayCommand OpenReinstallKitCommand => _openReinstallKitCommand ??= new RelayCommand(_ =>
            Views.ReinstallKitWindow.ShowFor(Application.Current));

        private void UpdateCacheStats() => ApplyCacheStats(OfflineService.GetCacheStats());

        // Отделено от чтения диска, чтобы InitializeAsync могла выполнить сам обход
        // каталога кэша в пуле потоков и применить готовые цифры уже в потоке UI.
        private void ApplyCacheStats((int count, long sizeMB) stats)
        {
            CacheStatsText = stats.count == 0
                ? "Кэш пуст"
                : $"{stats.count} файлов · {stats.sizeMB} МБ  ({OfflineService.CachePath})";
        }

        // Проверка «этот установщик уже в кэше» — самое дорогое место первичного
        // заполнения вкладки: на каждое подходящее приложение каталога (в поставляемом
        // каталоге их порядка сорока) OfflineService.HasCachedInstaller делает
        // Directory.Exists и до двух File.Exists, то есть больше сотни синхронных
        // обращений к диску суммарно. Обход отделён от построения списка, чтобы
        // InitializeAsync могла выполнить его в пуле потоков и создать сами элементы
        // уже в потоке UI. Метод статический и ничего в ViewModel не читает и не
        // меняет — это и есть гарантия того, что его безопасно звать из Task.Run.
        private static HashSet<string> ScanCachedAppIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var catalog = CatalogLoaderService.State.UsableCatalog;
            if (catalog == null) return ids;

            foreach (var app in catalog.Apps)
            {
                // Тот же отбор, что и в LoadCacheAppsList: опрашивать кэш у приложений,
                // которые в список всё равно не попадут, — лишние обращения к диску.
                if (!HashHelper.HasExpectedHash(app.Sha256) || string.IsNullOrEmpty(app.DownloadUrl))
                    continue;
                if (OfflineService.HasCachedInstaller(app.Id)) ids.Add(app.Id);
            }

            return ids;
        }

        /// <summary>
        /// Строит список приложений, доступных для докачивания в кэш.
        /// </summary>
        /// <param name="cachedIds">
        /// Готовый набор идентификаторов уже закэшированных приложений, посчитанный
        /// заранее методом <see cref="ScanCachedAppIds"/> (первое открытие вкладки —
        /// счёт идёт в пуле потоков). Если не передан, кэш опрашивается прямо здесь:
        /// это путь для перестроений после очистки кэша и после докачки, когда вкладка
        /// уже открыта, каталог кэша только что перебран и диск прогрет.
        /// </param>
        private void LoadCacheAppsList(HashSet<string>? cachedIds = null)
        {
            // UsableCatalog отдаёт каталог только со статусом Loaded — прежняя проверка
            // «null или пусто» теперь выражена самим состоянием загрузки.
            var catalog = CatalogLoaderService.State.UsableCatalog;
            if (catalog == null)
            {
                _cacheAppItems = new List<CacheAppItem>();
                FilteredCacheApps = _cacheAppItems;
                return;
            }

            bool IsCached(string id) =>
                cachedIds != null ? cachedIds.Contains(id) : OfflineService.HasCachedInstaller(id);

            // Кэшируются только приложения с прямой ссылкой и контрольной суммой SHA256.
            // Источник winget не поддерживает докачивание установщика в кэш, поэтому
            // winget-only приложения в этот список не попадают.
            _cacheAppItems = catalog.Apps
                .Where(a => HashHelper.HasExpectedHash(a.Sha256) &&
                            !string.IsNullOrEmpty(a.DownloadUrl))
                .OrderBy(a => a.Name)
                .Select(a => new CacheAppItem
                {
                    Id          = a.Id,
                    // Имя и категория переводятся здесь: в составной строке без русского
                    // текста вокруг перевод при показе их не найдёт.
                    DisplayName = $"{Tr(a.Name)}  [{Tr(a.Category)}]{(IsCached(a.Id) ? " ✅" : "")}",
                    DownloadUrl = a.DownloadUrl,
                    Sha256      = a.Sha256!
                })
                .ToList();

            ApplyCacheAppFilter();
        }

        private void SelectAllCache()
        {
            // L12: выбираем только видимые (не отфильтрованные поиском) элементы, а не весь
            // список — иначе «Выбрать все» тихо отмечало бы и скрытые фильтром приложения.
            foreach (var item in FilteredCacheApps) item.IsSelected = true;
        }

        private void SelectNoneCache()
        {
            foreach (var item in _cacheAppItems) item.IsSelected = false;
        }

        private void BrowseCachePath()
        {
            if (!IsCacheIdle) return;
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description         = Tr("Выберите папку для кэша установщиков"),
                ShowNewFolderButton = true
            };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            OfflineCachePathText = dlg.SelectedPath;
            UpdateCacheStats();
        }

        private void OpenCacheFolder()
        {
            try
            {
                OfflineService.EnsureCacheDir();
                Process.Start(new ProcessStartInfo(OfflineService.CachePath) { UseShellExecute = true });
            }
            catch (Exception ex) { AppLogger.Write($"❌ {ex.Message}"); }
        }

        /// <summary>
        /// Пока идёт докачка в кэш или сборка переносного набора, кэш нельзя ни очистить,
        /// ни перенести в другую папку: файлы удалялись бы из-под записи и чтения.
        /// </summary>
        private bool IsCacheIdle => !IsDownloadingToCache && !_buildingKit;

        private void ClearCache()
        {
            if (!IsCacheIdle) return;
            var r = MessageBox.Show("Удалить все кэшированные установщики?",
                "Очистка кэша", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
            // Синхронная команда: исключение (файл занят антивирусом) ушло бы в
            // необработанные исключения окна.
            bool cleared = false;
            try { cleared = OfflineService.ClearCache(); }
            catch (Exception ex) { AppLogger.Write($"❌ {ex.Message}"); }
            UpdateCacheStats();
            LoadCacheAppsList();
            AppLogger.Write(cleared ? "✅ Кэш очищен" : "⚠ Кэш очищен не полностью: часть файлов занята или папка не принадлежит Ven4Tools");
        }

        private bool _isDownloadingToCache;
        public bool IsDownloadingToCache
        {
            get => _isDownloadingToCache;
            private set { if (SetField(ref _isDownloadingToCache, value)) DownloadToCacheCommand.RaiseCanExecuteChanged(); }
        }

        private string _cacheLogText = "";
        public string CacheLogText { get => _cacheLogText; private set => SetField(ref _cacheLogText, value); }

        private void AppendCacheLog(string line)
        {
            CacheLogText += line;
            CacheLogAppended?.Invoke();
        }

        private double _cacheProgressValue;
        public double CacheProgressValue { get => _cacheProgressValue; private set => SetField(ref _cacheProgressValue, value); }

        private bool _showCacheProgress;
        public bool ShowCacheProgress { get => _showCacheProgress; private set => SetField(ref _showCacheProgress, value); }

        private bool _showCacheLog;
        public bool ShowCacheLog { get => _showCacheLog; private set => SetField(ref _showCacheLog, value); }

        private bool _showCancelCacheDownload;
        public bool ShowCancelCacheDownload { get => _showCancelCacheDownload; private set => SetField(ref _showCancelCacheDownload, value); }

        private bool _canCancelCacheDownload = true;
        public bool CanCancelCacheDownload { get => _canCancelCacheDownload; private set => SetField(ref _canCancelCacheDownload, value); }

        private async Task RunDownloadToCacheAsync()
        {
            if (IsDownloadingToCache || _buildingKit) return;

            var selected = _cacheAppItems.Where(a => a.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Не выбрано ни одного приложения.", "Нет выбора",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsDownloadingToCache = true;
            _cacheCts = new CancellationTokenSource();
            var token = _cacheCts.Token;

            ShowCancelCacheDownload = true;
            CanCancelCacheDownload  = true;
            ShowCacheProgress       = true;
            ShowCacheLog            = true;
            CacheLogText            = "";

            // Вся подготовка — внутри try: исключение здесь (например, недопустимый путь
            // кэша в EnsureCacheDir) не должно ронять команду мимо finally.
            try
            {
                SaveOfflineSettings();
                OfflineService.EnsureCacheDir();

                var http = _httpClient;
                int done = 0, saved = 0, total = selected.Count, errors = 0;

                foreach (var item in selected)
                {
                    if (token.IsCancellationRequested) break;

                    // Ven4Tools.Models.App — полное имя, чтобы не столкнуться с
                    // System.Windows.Application (using System.Windows уже есть в проекте).
                    var app = new Ven4Tools.Models.App
                    {
                        Id          = item.Id,
                        Name        = item.DisplayName.Split('[')[0].Trim().TrimEnd(' ', '✅').Trim(),
                        DownloadUrl = item.DownloadUrl,
                        Sha256      = item.Sha256
                    };

                    var progress = new Progress<(string status, int pct)>(v =>
                    {
                        if (v.pct >= 0) CacheProgressValue = v.pct;
                        AppendCacheLog($"[{DateTime.Now:HH:mm:ss}] {v.status}\n");
                    });

                    try
                    {
                        bool ok = await OfflineService.CacheInstallerDirectAsync(app, http, progress, token);
                        if (ok) saved++; else errors++;
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        AppendCacheLog($"❌ {app.Name}: {ex.Message}\n");
                        errors++;
                    }

                    done++;
                    CacheProgressValue = (double)done / total * 100;
                }

                string summary = token.IsCancellationRequested
                    ? $"⏹ Остановлено. Скачано: {saved}/{total}"
                    : errors > 0 ? $"⚠ Скачано: {saved}/{total}, ошибок: {errors}"
                    : $"✅ Готово: {saved}/{total}";
                AppendCacheLog($"\n{summary}\n");
                AppLogger.Write(summary);
            }
            catch (Exception ex)
            {
                AppendCacheLog($"❌ Ошибка: {ex.Message}\n");
                AppLogger.Write($"❌ Ошибка кэширования: {ex.Message}");
            }
            finally
            {
                IsDownloadingToCache    = false;
                ShowCancelCacheDownload = false;
                CanCancelCacheDownload  = true;
                CacheProgressValue      = 0;
                UpdateCacheStats();
                LoadCacheAppsList();

                _cacheCts.Dispose();
                _cacheCts = null;
            }
        }

        private void CancelCacheDownload()
        {
            _cacheCts?.Cancel();
            CanCancelCacheDownload = false;
        }
    }
}
