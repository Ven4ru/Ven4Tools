using System;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    /// <summary>
    /// «История» и журнал неудач для обновлений и импорта: раньше туда попадали только
    /// установки из каталога.
    /// </summary>
    internal static class WingetHistory
    {
        public static async Task RecordAsync(string wingetId, string name, string source, bool ok, string reason)
        {
            try
            {
                var app = CatalogLoaderService.State.Catalog?.Apps.FirstOrDefault(
                    a => string.Equals(a.WingetId, wingetId, StringComparison.OrdinalIgnoreCase));
                // Журнал неудач лаунчер предлагает опубликовать: названия программ не из каталога
                // туда не пишем.
                if (!ok && app != null) InstallFailureService.Append(app.Name, app.Id, "winget", reason);
                if (!ProfileService.Current.SaveInstallHistory) return;
                await InstallHistoryService.Instance.TrackAsync(
                    app?.Id ?? HistoryEntry.WingetOnlyPrefix + wingetId, app?.Name ?? name, source, app?.Category ?? "", ok);
            }
            catch (Exception ex) { AppLogger.Write($"[WingetHistory] {name}: {ex.Message}"); }
        }
    }
}
