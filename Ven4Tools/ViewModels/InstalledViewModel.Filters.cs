using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class InstalledViewModel
    {
        // ── Фильтрация ─────────────────────────────────────────────────────────

        private void ApplyFilter()
        {
            string search = SearchText.Trim().ToLowerInvariant();

            IEnumerable<InstalledApp> filtered = _allApps;

            if (IsUnknownFilterSelected)
                filtered = filtered.Where(a => a.IsUnknownSource);

            if (OnlyUpdates)
                filtered = filtered.Where(IsCountedUpdate);

            if (!string.IsNullOrEmpty(search))
                filtered = filtered.Where(a =>
                    a.Name.ToLowerInvariant().Contains(search) ||
                    a.WingetId.ToLowerInvariant().Contains(search));

            // Сортировка отображаемого списка
            filtered = SortIndex switch
            {
                1 => filtered.OrderBy(a => a.Version, NaturalVersionComparer.Instance),            // по версии
                2 => filtered.OrderByDescending(a => a.HasUpdate)                                 // сначала с обновлениями
                             .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
                _ => filtered.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)              // по имени
            };

            DisplayedApps = filtered.ToList();
            RecomputeStats();
            RecomputeSelectAllState();
            // Доступность «Обновить/Удалить выбранные» считается по DisplayedApps, а он
            // только что сменился (фильтр, перезагрузка списка, удаление строк) — без
            // пересчёта кнопки оставались включёнными по уже не отображаемым строкам.
            RecomputeCanActOnSelection();
            UpdateListState();
        }

        // Пропущенные версии (🔕): читаются вместе со списком, а не на каждый ввод в поиск.
        private Func<string, string, bool> _isIgnored = (_, _) => false;
        private bool _listFailed;

        /// <summary>
        /// Обновление, которое входит в число на «Обзоре». Пропущенные (🔕) и те, что winget
        /// обновляет только по прямой команде, остаются в общем списке со своей кнопкой.
        /// </summary>
        private bool IsCountedUpdate(InstalledApp app) =>
            app.HasUpdate && !_isIgnored(app.WingetId, app.Available)
            && (!AvailableUpdates.IsKnown || AvailableUpdates.Find(app.WingetId) != null);

        /// <summary>Что на месте списка: он сам, «под фильтр ничего не подходит» или сбой winget.</summary>
        private void UpdateListState()
        {
            if (IsLoading) return;
            if (DisplayedApps.Count > 0)
            {
                ShowState("list");
                return;
            }
            EmptyMessage = DescribeEmpty(_listFailed, _allApps.Count, OnlyUpdates,
                otherFilters: IsUnknownFilterSelected || SearchText.Trim().Length > 0);
            ShowState("empty");
        }

        internal static string DescribeEmpty(bool listFailed, int total, bool onlyUpdates, bool otherFilters)
        {
            if (listFailed) return "❌ winget не ответил — список установленных не получен";
            if (total == 0) return EmptyMessageDefault;
            return onlyUpdates && !otherFilters
                ? "Обновлений нет"
                : "Ничего не найдено. Измените поиск или фильтр.";
        }

        private void RecomputeStats()
        {
            // Список не получен: «Всего: 0» было бы неправдой.
            if (_listFailed) { StatsText = ""; return; }
            int total   = _allApps.Count;
            int updates = AvailableUpdates.IsKnown ? AvailableUpdates.Count : _allApps.Count(IsCountedUpdate);
            int unknown = _allApps.Count(a => a.IsUnknownSource);
            StatsText = $"Всего: {total}  |  Обновлений: {updates}  |  Неизвестных: {unknown}";
        }

        private async Task RunRefreshAsync()
        {
            if (IsRefreshing || IsUpgradingAll) return;
            try
            {
                IsRefreshing = true;
                // Сброс кэша предзагрузки — "Обновить" всегда идёт напрямую в winget
                lock (_preloadLock)
                {
                    _preloadTask = null;
                    _cachedRawOutput = null;
                }
                await LoadAppsAsync(forceUpdates: true);
            }
            catch (Exception ex) { AppLogger.Write($"❌ Ошибка: {ex.Message}"); }
            finally { IsRefreshing = false; }
        }
    }
}
