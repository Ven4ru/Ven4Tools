using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class InstalledViewModel
    {
        // ── Загрузка ────────────────────────────────────────────────────────────

        public Task LoadAppsAsync() => LoadAppsAsync(forceUpdates: false);

        private async Task LoadAppsAsync(bool forceUpdates)
        {
            ShowState("loading");

            // Под try — и сам запуск winget, а не только разбор его вывода: при
            // отсутствующем winget RunAsync бросает InvalidOperationException, и раньше
            // это исключение вылетало мимо обработчика. Вызов из Loaded его никому не
            // показывал, и вкладка навсегда оставалась на «Получение списка...».
            try
            {
                // В параноидальном режиме лишний раз winget не запускаем: число обновлений
                // тогда считается по колонке списка.
                Task<bool> updates = OfflineService.IsOffline || ProfileService.Current.ParanoidMode
                    ? Task.FromResult(false)
                    : forceUpdates ? AvailableUpdates.RefreshAsync() : AvailableUpdates.RefreshIfStaleAsync();
                string rawOutput;
                Task? preload;
                lock (_preloadLock) { preload = _preloadTask; }
                if (preload != null)
                {
                    LoadingMessage = preload.IsCompleted
                        ? "⏳ Загрузка списка приложений..."
                        : "⏳ Почти готово, дожидаемся предзагрузки...";
                    // Сбой предзагрузки уже записан в журнал внутри самой задачи — здесь только
                    // не даём ему всплыть повторно, кэш в этом случае просто пуст.
                    try { await preload; } catch { }
                    // Чтение и обнуление кэша — атомарно под блокировкой
                    lock (_preloadLock)
                    {
                        rawOutput = _cachedRawOutput ?? string.Empty;
                        _preloadTask = null;
                        _cachedRawOutput = null;
                    }
                }
                else
                {
                    LoadingMessage = "⏳ Получение списка установленных приложений...";
                    var (_, output) = await WingetRunner.RunAsync(
                        $"list {WingetArgs.NonInteractiveLine}");
                    rawOutput = output;
                }

                _allApps = ParseWingetList(rawOutput);
                _isIgnored = AvailableUpdates.IgnoredFilter();
                // Пустого списка программ на живой Windows не бывает: это несработавший winget,
                // с каким бы кодом он ни завершился.
                _listFailed = _allApps.Count == 0;
                ShowState("list"); // дальше состояние уточняет ApplyFilter
                ApplyFilter();

                // Список уже виден; ответ об обновлениях уточняет число и фильтр.
                await updates;
                ApplyFilter();
            }
            catch (Exception ex)
            {
                // Причина нужна в журнале: на экране остаётся одна строка сообщения,
                // а у сбоя winget бывает содержательный внутренний текст.
                AppLogger.Write(ex, "InstalledViewModel.LoadAppsAsync");
                // Именно «пусто», а не «загрузка»: состояние загрузки рисует бесконечную
                // полосу прогресса, и сообщение об ошибке под крутящейся полосой читалось
                // так, будто работа всё ещё идёт.
                EmptyMessage = $"❌ Ошибка: {ex.Message}";
                ShowState("empty");
            }
        }

        internal static List<InstalledApp> ParseWingetList(string raw)
        {
            var result = new List<InstalledApp>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            // Убрать ANSI, нормализовать переводы строк
            var lines = WingetRunner.StripAnsi(raw).Replace("\r", "").Split('\n');

            // Ищем строку-заголовок: поддерживаем английский и русский вывод winget
            int headerIdx = Array.FindIndex(lines, l =>
                (l.Contains("Name") && l.Contains("Id") && l.Contains("Version")) ||
                (l.Contains("Имя")  && l.Contains("ИД") && l.Contains("Версия")));
            if (headerIdx < 0) return result;

            string header = lines[headerIdx];
            bool isRu = !header.Contains("Name");

            string nameCol      = isRu ? "Имя"      : "Name";
            string idCol        = isRu ? "ИД"        : "Id";
            string versionCol   = isRu ? "Версия"    : "Version";
            // Колонка «Доступна» в русском winget встречается в двух написаниях
            // («Доступна» у новых сборок, «Доступно» у части старых).
            string[] availableCols = isRu ? new[] { "Доступна", "Доступно" } : new[] { "Available" };
            string sourceCol    = isRu ? "Источник"  : "Source";

            // Убрать мусор до начала заголовка "Name"/"Имя" (ANSI-артефакты, отступы)
            int namePos = header.IndexOf(nameCol, StringComparison.Ordinal);
            if (namePos < 0) return result;
            int offset = namePos;

            // Позиции колонок относительно начала первой колонки
            int colName      = 0;
            int colId        = header.IndexOf(idCol,        namePos, StringComparison.Ordinal) - offset;
            int colVersion   = header.IndexOf(versionCol,   namePos, StringComparison.Ordinal) - offset;
            int colAvailable = -1;
            foreach (var key in availableCols)
            {
                int idx = header.IndexOf(key, namePos, StringComparison.Ordinal);
                if (idx >= 0) { colAvailable = idx - offset; break; }
            }
            int colSource    = header.IndexOf(sourceCol,    namePos, StringComparison.Ordinal) - offset;
            if (colId <= 0 || colVersion <= 0) return result;
            if (colAvailable <= colVersion) colAvailable = -1;
            if (colSource    <= colVersion) colSource    = -1;

            // Конец колонки «Версия» — начало БЛИЖАЙШЕЙ следующей колонки. Когда ни у
            // одного пакета нет обновления, winget (особенно старые сборки на Windows 10)
            // вообще не выводит колонку Available, и прежний разбор брал версию до конца
            // строки — в неё попадал «Источник» («2.2.28604.0  winget»).
            int versionEnd = colAvailable >= 0 ? colAvailable : colSource;

            bool started = false;
            for (int i = headerIdx + 1; i < lines.Length; i++)
            {
                string rawLine = lines[i];
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    if (started) break; // пустая строка = начало футера
                    continue;
                }

                // Пропускаем строку-разделитель из дефисов — общим критерием
                // WingetRunner.IsTableSeparator, а не собственной копией условия
                if (WingetRunner.IsTableSeparator(rawLine)) continue;

                // Выровнять строку по offset заголовка
                string line = rawLine.Length > offset ? rawLine.Substring(offset) : rawLine;

                string name      = Extract(line, colName,    colId);
                string id        = Extract(line, colId,      colVersion);
                string version   = Extract(line, colVersion, versionEnd >= 0 ? versionEnd : line.Length);
                string available = colAvailable >= 0 ? Extract(line, colAvailable, colSource >= 0 ? colSource : line.Length) : "";
                string source    = colSource    >= 0 ? Extract(line, colSource,    line.Length) : "";

                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id)) continue;

                started = true;
                result.Add(new InstalledApp
                {
                    Name      = name.Trim(),
                    WingetId  = id.Trim(),
                    Version   = version.Trim(),
                    Available = available.Trim(),
                    Source    = source.Trim()
                });
            }

            MarkVariants(result);
            return result;
        }

        /// <summary>
        /// Плашка различия у строк-«дублей» (одно название встречается дважды и больше):
        /// архитектура, если в группе она разная; иначе область установки, если разная;
        /// иначе — архитектура, если известна у каждой строки (например, обе x64, но версии
        /// разные). Строки без дубля плашки не получают — в обычном списке она была бы шумом.
        /// </summary>
        internal static void MarkVariants(List<InstalledApp> apps)
        {
            foreach (var group in apps.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
            {
                var rows = group.ToList();
                if (rows.Count < 2) continue;

                bool archDiffers = rows.All(r => r.Architecture != null)
                                   && rows.Select(r => r.Architecture).Distinct().Count() > 1;
                bool scopeDiffers = rows.All(r => r.IsUserScope != null)
                                    && rows.Select(r => r.IsUserScope).Distinct().Count() > 1;

                foreach (var r in rows)
                {
                    if (archDiffers)
                        r.VariantTag = r.Architecture!;
                    else if (scopeDiffers)
                        r.VariantTag = r.IsUserScope == true ? "для пользователя" : "для всех";
                    else
                        r.VariantTag = r.Architecture ?? (r.IsUserScope switch
                        {
                            true => "для пользователя",
                            false => "для всех",
                            _ => ""
                        });
                }
            }
        }

        private static string Extract(string line, int from, int to)
        {
            if (from >= line.Length) return "";
            int end = Math.Min(to, line.Length);
            return line.Substring(from, end - from);
        }
    }
}
