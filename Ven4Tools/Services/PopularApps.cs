using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace Ven4Tools.Services;

// Never use remote data to add apps, URLs or commands.
internal static class PopularApps
{
    internal const string Key = "$popular";
    private static readonly string[] Editorial =
    {
        "google-chrome", "yandex-browser", "adobe-acrobat-reader", "winrar",
        "7zip", "firefox", "vlc", "libreoffice",
        "sumatra-pdf", "notepad-plus-plus", "everything", "keepassxc"
    };

    private static volatile string[] picks = Editorial;
    private static readonly HttpClient Reader = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 2048 };
    private static DateTime refreshed;

    internal static string[]? Parse(string json, IEnumerable<string> allowed)
    {
        var ids = System.Text.Json.JsonSerializer.Deserialize<string[]>(json);
        if (ids == null || ids.Length != 12 || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 12)
            return null;
        var valid = allowed.ToHashSet(StringComparer.Ordinal);
        return ids.All(id => !string.IsNullOrEmpty(id) && valid.Contains(id)) ? ids : null;
    }

    internal static async Task<bool> RefreshAsync(IEnumerable<string> allowed)
    {
        if (OfflineService.IsOffline || !ProfileService.StatisticsProfileReady ||
            ProfileService.Current.ParanoidMode || refreshed == DateTime.UtcNow.Date) return false;
        try
        {
            string json = await Reader.GetStringAsync("https://ven4tools.ru/api/popular.php");
            var next = Parse(json, allowed) ?? Editorial;
            refreshed = DateTime.UtcNow.Date;
            bool changed = !picks.SequenceEqual(next);
            picks = next;
            return changed;
        }
        catch (Exception) { return false; }
    }

    internal static int Rank(string appId) =>
        Array.FindIndex(picks, id => StringComparer.OrdinalIgnoreCase.Equals(id, appId));

    internal static bool Includes(string? appId, bool userAdded) =>
        !userAdded && appId is not null && Rank(appId) >= 0;

    internal static bool Matches(string? filter, string category, string appId, bool userAdded) =>
        filter == null || (filter == Key ? Includes(appId, userAdded) : filter == category);
}
