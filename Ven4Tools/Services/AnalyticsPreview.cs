using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System;
using Microsoft.Win32;
using Ven4Tools.Models;

namespace Ven4Tools.Services;

internal static class InstallStatistics
{
    internal static string? Candidate(bool consent, bool offline, bool privateMode,
        bool custom, bool skipped, InstallOutcome outcome, string appId)
    {
        if (!consent || offline || privateMode || custom || skipped ||
            outcome != InstallOutcome.ConfirmedSuccess ||
            string.IsNullOrEmpty(appId) || appId.Length > 64) return null;
        foreach (char ch in appId)
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-' && ch != '.') return null;
        return appId;
    }

    private const string Key = @"Software\Ven4Tools";
    private const string Value = "InstallStatsConsent_20261216_1";
    internal static bool Enabled
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key);
                return k?.GetValue(Value) is int v && v == 1;
            }
            catch { return false; }
        }
    }

    internal static bool Set(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (enabled) k.SetValue(Value, 1, RegistryValueKind.DWord);
            else
            {
                Interlocked.Exchange(ref lifetime, new CancellationTokenSource()).Cancel();
                k.DeleteValue(Value, false);
            }
            return Enabled == enabled;
        }
        catch { return false; }
    }

    private static CancellationTokenSource lifetime = new();
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(3) };

    private static readonly Lazy<System.Collections.Generic.HashSet<string>> Known = new(() =>
    {
        using var stream = typeof(InstallStatistics).Assembly.GetManifestResourceStream("Ven4Tools.Resources.embedded_catalog.json");
        using var reader = new System.IO.StreamReader(stream!);
        var catalog = Newtonsoft.Json.JsonConvert.DeserializeObject<MasterCatalog>(reader.ReadToEnd());
        return catalog!.Apps.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
    });

    internal static string? Payload(string id) =>
        Known.Value.Contains(id) ? "{\"consent\":\"2026-12-16.1\",\"app\":\"" + id + "\"}" : null;

    internal static async Task ReportAsync(bool custom, bool skipped, InstallOutcome outcome, string appId)
    {
        try
        {
            var token = Volatile.Read(ref lifetime).Token;
            var id = Candidate(Enabled, OfflineService.IsOffline,
                !ProfileService.StatisticsProfileReady || ProfileService.Current.ParanoidMode, custom, skipped, outcome, appId);
            if (id == null || Payload(id) is not string json) return;
            using var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            if (!Enabled || OfflineService.IsOffline || ProfileService.Current.ParanoidMode) return;
            using var response = await Client.PostAsync("https://ven4tools.ru/api/install-stat.php", body, token).ConfigureAwait(false);
        }
        catch (Exception) { /* Optional, never queue or retry. */ }
    }
}
