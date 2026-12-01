using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Shared;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Единственный источник «что можно обновить»: таблица <c>winget upgrade --include-unknown</c>
    /// без версий, пропущенных в каталоге (🔕). «Обзор», уведомление, «Настройки» и
    /// «Установленные» раньше считали это число каждый по-своему.
    /// </summary>
    public static class AvailableUpdates
    {
        /// <param name="WingetId">Идентификатор пакета; с «…» в конце, если winget его обрезал.</param>
        public sealed record Entry(string WingetId, string Name, string Version, string Available);

        /// <param name="Unreadable">Строки таблицы, из которых идентификатор не извлечь.</param>
        internal sealed record Parsed(IReadOnlyList<Entry> Entries, int Unreadable);

        private sealed record State(Parsed Data, DateTime TakenUtc, int InstalledVersion);

        private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);
        // «winget upgrade» без обновлений: «не найдено установленных пакетов» и «обновление неприменимо».
        private static readonly int[] NothingFoundCodes = { unchecked((int)0x8A150014), unchecked((int)0x8A15002B) };
        private const int MinPrefix = 6;

        private static readonly object _lock = new();
        private static State? _state;
        private static int _count = -1;

        static AvailableUpdates()
        {
            // Пропущенные версии сопоставляются с пакетами по каталогу.
            CatalogLoaderService.CatalogReady += _ => Recount();
        }

        /// <summary>Список или число изменились. Приходит из любого потока.</summary>
        public static event Action? Changed;

        /// <summary>Проверка состоялась, <see cref="Find"/> отвечает по делу.</summary>
        public static bool IsKnown { get { lock (_lock) return _state != null; } }

        /// <summary>Сколько программ можно обновить; -1: не проверено.</summary>
        public static int Count { get { lock (_lock) return _count; } }

        /// <summary>Обновления без пропущенных версий; пусто, если не проверено.</summary>
        public static IReadOnlyList<Entry> Entries
        {
            get
            {
                State? state;
                lock (_lock) state = _state;
                if (state == null) return Array.Empty<Entry>();
                var ignored = IgnoredFilter();
                return state.Data.Entries.Where(e => !ignored(e.WingetId, e.Available)).ToList();
            }
        }

        /// <summary>Строки, которые winget показал, но разобрать их нельзя.</summary>
        internal static int UnreadableCount { get { lock (_lock) return _state?.Data.Unreadable ?? 0; } }

        /// <summary>
        /// Обновление для пакета, в том числе пропущенное (🔕); null: обновления нет или не
        /// проверено (см. <see cref="IsKnown"/>).
        /// </summary>
        public static Entry? Find(string? wingetId)
        {
            if (string.IsNullOrEmpty(wingetId)) return null;
            State? state;
            lock (_lock) state = _state;
            return state == null ? null : Unambiguous(FindIn(state.Data.Entries, wingetId));
        }

        /// <summary>Спрашивает winget заново.</summary>
        /// <returns>false: офлайн-режим или winget не ответил.</returns>
        public static async Task<bool> RefreshAsync(CancellationToken ct = default)
        {
            if (OfflineService.IsOffline) return false;
            int version = InstalledAppsChanges.Version;
            Parsed? parsed = null;
            try
            {
                var (code, output) = await WingetRunner.RunAsync(
                    WingetArgs.Query("upgrade", "--include-unknown"), TimeSpan.FromMinutes(3), ct);
                ct.ThrowIfCancellationRequested();
                parsed = Parse(output);
                if (IsCheckFailed(code, parsed.Entries.Count + parsed.Unreadable))
                {
                    AppLogger.Write($"[AvailableUpdates] winget upgrade: код {code}, таблицы нет — число обновлений неизвестно");
                    parsed = null;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Write($"[AvailableUpdates] winget upgrade: {ex.Message}"); }

            lock (_lock) _state = parsed == null ? null : new State(parsed, DateTime.UtcNow, version);
            Recount(always: true);
            return parsed != null;
        }

        /// <summary>Спрашивает winget, только если прошлый ответ устарел или состав программ менялся.</summary>
        public static Task<bool> RefreshIfStaleAsync(CancellationToken ct = default)
        {
            lock (_lock)
                if (_state is { } s && s.InstalledVersion == InstalledAppsChanges.Version
                    && DateTime.UtcNow - s.TakenUtc < FreshFor)
                    return Task.FromResult(true);
            return RefreshAsync(ct);
        }

        /// <summary>Пакет обновлён: до следующей проверки его больше не считаем.</summary>
        public static void Forget(string? wingetId)
        {
            if (string.IsNullOrEmpty(wingetId)) return;
            lock (_lock)
            {
                if (_state is not { } s || Unambiguous(FindIn(s.Data.Entries, wingetId)) is not { } entry) return;
                _state = s with { Data = s.Data with { Entries = s.Data.Entries.Where(e => e != entry).ToList() } };
            }
            Recount(always: true);
        }

        /// <summary>Пересчёт без winget: изменились пропущенные версии или каталог.</summary>
        internal static void Recount(bool always = false)
        {
            State? state;
            lock (_lock) state = _state;
            int count = state == null ? -1 : CountOf(state.Data, IgnoredFilter());
            lock (_lock)
            {
                if (_count == count && !always) return;
                _count = count;
            }
            Changed?.Invoke();
        }

        /// <summary>
        /// «Пропустить это обновление» 🔕 из каталога. Хранится по Id каталога, winget отвечает
        /// идентификатором пакета.
        /// </summary>
        internal static Func<string, string, bool> IgnoredFilter()
        {
            var ignored = new IgnoredUpdatesService();
            var pairs = (CatalogLoaderService.State.Catalog?.Apps ?? new List<Models.App>())
                .Where(a => !string.IsNullOrEmpty(a.WingetId))
                .Select(a => (Id: a.WingetId!, Version: ignored.GetIgnoredVersion(a.Id)))
                .Where(p => p.Version != null)
                .ToList();
            return (wingetId, available) => pairs.Any(p => p.Version == available && SameId(p.Id, wingetId));
        }

        // ── Чистая логика ──────────────────────────────────────────────────────

        internal static int CountOf(Parsed data, Func<string, string, bool> ignored) =>
            data.Entries.Count(e => !ignored(e.WingetId, e.Available)) + data.Unreadable;

        /// <summary>
        /// Проверка не состоялась: winget вернул ошибку и ни одной строки. Раньше неудачей
        /// считался только код -1, а недоступный источник читался как «всё актуально».
        /// </summary>
        internal static bool IsCheckFailed(int exitCode, int rows) =>
            rows == 0 && exitCode != 0 && !NothingFoundCodes.Contains(exitCode);

        /// <summary>Таблица «winget upgrade», в том числе строки с обрезанным идентификатором.</summary>
        internal static Parsed Parse(string? output)
        {
            output = NormalizeCarriage(output);
            int rows = WingetOutputParser.ParseUpgradeTableRows(output).Count;
            var full = WingetOutputParser.ParseUpgradeEntries(output);
            var known = new HashSet<string>(full.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
            var entries = full.Select(e => new Entry(e.Id, e.Name, e.Version, e.Available)).ToList();

            // Общий разбор пропускает обрезанный идентификатор («Adobe.Acrobat.Reader.64-…»):
            // подставляем на место многоточия допустимый знак и берём то, что добавилось.
            foreach (var e in WingetOutputParser.ParseUpgradeEntries(output.Replace('…', '_')))
                if (!known.Contains(e.Id) && e.Id.EndsWith('_'))
                    entries.Add(new Entry(e.Id[..^1] + "…", RestoreEllipsis(e.Name), e.Version, RestoreEllipsis(e.Available)));

            return new Parsed(entries, Math.Max(0, rows - entries.Count));

            static string RestoreEllipsis(string s) => s.EndsWith('_') ? s[..^1] + "…" : s;
        }

        // Ход рисуется возвратом каретки в строке заголовка: остаётся то, что после последнего.
        private static string NormalizeCarriage(string? output) =>
            string.Join('\n', (output ?? "").Split('\n').Select(l =>
            {
                string line = l.TrimEnd('\r');
                int at = line.LastIndexOf('\r');
                return at >= 0 ? line[(at + 1)..] : line;
            }));

        /// <summary>Обрезанный идентификатор подошёл нескольким программам каталога — чья это строка, неизвестно.</summary>
        private static Entry? Unambiguous(Entry? entry) =>
            entry != null && entry.WingetId.EndsWith('…')
            && (CatalogLoaderService.State.Catalog?.Apps ?? new List<Models.App>())
                .Count(a => !string.IsNullOrEmpty(a.WingetId) && SameId(a.WingetId!, entry.WingetId)) > 1
                ? null : entry;

        internal static Entry? FindIn(IReadOnlyList<Entry> entries, string wingetId) =>
            entries.FirstOrDefault(e => string.Equals(e.WingetId, wingetId, StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => SameId(e.WingetId, wingetId));

        /// <summary>Тот же пакет; обрезанный многоточием идентификатор сравнивается по началу.</summary>
        internal static bool SameId(string a, string b)
        {
            bool cutA = a.EndsWith('…'), cutB = b.EndsWith('…');
            if (!cutA && !cutB) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            string pa = a.TrimEnd('…'), pb = b.TrimEnd('…');
            if (cutA && cutB)
                return Math.Min(pa.Length, pb.Length) >= MinPrefix &&
                       (pa.StartsWith(pb, StringComparison.OrdinalIgnoreCase) || pb.StartsWith(pa, StringComparison.OrdinalIgnoreCase));
            return cutA
                ? pa.Length >= MinPrefix && pb.StartsWith(pa, StringComparison.OrdinalIgnoreCase)
                : pb.Length >= MinPrefix && pa.StartsWith(pb, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Полный идентификатор по обрезанному. «winget list --id» ищет по части, а в таблице из
        /// одной строки место под идентификатор есть. Несколько совпадений: null, угадывать нельзя.
        /// </summary>
        internal static async Task<string?> ResolveFullIdAsync(string wingetId)
        {
            if (string.IsNullOrWhiteSpace(wingetId)) return null;
            if (!wingetId.Contains('…')) return CommandLineGuard.ValidateId(wingetId) ? wingetId : null;
            string prefix = wingetId.TrimEnd('…');
            if (prefix.Length < MinPrefix || !CommandLineGuard.ValidateId(prefix)) return null;
            var (_, output) = await WingetRunner.RunAsync(WingetArgs.Query("list", "--id", prefix));
            return SingleFullId(ViewModels.InstalledViewModel.ParseWingetList(output).Select(r => r.WingetId), wingetId);
        }

        internal static string? SingleFullId(IEnumerable<string> found, string wingetId)
        {
            var ids = found.Where(id => SameId(id, wingetId)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return ids.Count == 1 && CommandLineGuard.ValidateId(ids[0]) ? ids[0] : null;
        }
    }
}
