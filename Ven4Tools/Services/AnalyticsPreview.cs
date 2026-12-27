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
            lock (Gate) return !suspended && ReadConsent();
        }
    }

    private static bool ReadConsent()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Value) is int v && v == 1;
        }
        catch { return false; }
    }

    private static readonly object Gate = new();
    private static bool suspended;
    private static string? status;

    internal static bool Set(bool enabled)
    {
        CancellationTokenSource? previous = null;
        try
        {
            lock (Gate)
            {
                if (!enabled)
                {
                    suspended = true;
                    previous = lifetime;
                    lifetime = new();
                    status = null;
                    Delivery.Clear();
                }
                using var k = Registry.CurrentUser.CreateSubKey(Key);
                if (enabled) k.SetValue(Value, 1, RegistryValueKind.DWord);
                else k.DeleteValue(Value, false);
                if (ReadConsent() != enabled) return false;
                suspended = !enabled;
                return true;
            }
        }
        catch { return false; }
        finally { previous?.Cancel(); }
    }

    private static CancellationTokenSource lifetime = new();
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(4)
    }) { Timeout = TimeSpan.FromSeconds(7) };

    private static readonly Lazy<System.Collections.Generic.HashSet<string>> Known = new(() =>
    {
        using var stream = typeof(InstallStatistics).Assembly.GetManifestResourceStream("Ven4Tools.Resources.embedded_catalog.json");
        using var reader = new System.IO.StreamReader(stream!);
        var catalog = Newtonsoft.Json.JsonConvert.DeserializeObject<MasterCatalog>(reader.ReadToEnd());
        return catalog!.Apps.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
    });

    internal static string? Payload(string id) =>
        Known.Value.Contains(id) ? "{\"consent\":\"2026-12-16.1\",\"app\":\"" + id + "\"}" : null;

    private static bool Allowed() => Enabled && !OfflineService.IsOffline &&
        ProfileService.StatisticsProfileReady && !ProfileService.Current.ParanoidMode;

    internal static string Diagnostic(bool en)
    {
        if (!Enabled) return en ? "Sharing is off." : "Передача отключена.";
        if (!Allowed()) return en ? "Blocked by offline mode or profile settings." : "Передача приостановлена офлайн-режимом или настройками профиля.";
        lock (Gate) return Describe(status, en);
    }

    internal static string Describe(string? code, bool en) => code switch
    {
        null => en ? "No attempts this session." : "В этом сеансе попыток ещё не было.",
        "ok" => en ? "Accepted by server." : "Сервер подтвердил приём.",
        "retry" => en ? "Waiting to retry." : "Ожидается повторная попытка.",
        "sending" => en ? "Sending." : "Идёт отправка.",
        "skipped" => en ? "Skipped by counting rules." : "Не учитывается по правилам статистики.",
        "unknown" => en ? "Delivery unconfirmed. Not repeated to avoid duplicates." : "Приём не подтверждён. Повтор мог бы создать дубль.",
        "network" => en ? "Connection failed." : "Не удалось подключиться.",
        "tls" => en ? "Secure connection failed." : "Ошибка защищённого соединения.",
        "blocked" => en ? "Sharing was paused." : "Передача была приостановлена.",
        "error" => en ? "Local error." : "Локальная ошибка.",
        _ => "HTTP " + code
    };

    // Только текущий сеанс и известные программы. Никаких адресов, путей и текстов исключений.
    private static readonly System.Collections.Generic.Dictionary<string, string> Delivery = new(StringComparer.Ordinal);

    internal static System.Collections.Generic.Dictionary<string, string>? Snapshot(System.Collections.Generic.IEnumerable<string> installed)
    {
        try
        {
            lock (Gate)
            {
                if (!Allowed()) return null;
                var result = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var id in installed)
                    if (Delivery.TryGetValue(id, out var value)) result[id] = value;
                return result.Count == 0 ? null : result;
            }
        }
        catch { return null; }
    }

    private static readonly System.Collections.Generic.HashSet<Task> Pending = new();

    // Согласие должно действовать и до начала установки, и при отправке.
    internal static CancellationToken? Begin(bool custom)
    {
        if (custom) return null;
        try
        {
            lock (Gate) return Allowed() ? lifetime.Token : null;
        }
        catch { return null; }
    }

    internal static void Submit(CancellationToken session, bool custom, bool skipped, InstallOutcome outcome, string appId)
    {
        var task = ReportAsync(session, custom, skipped, outcome, appId);
        if (task.IsCompleted) return;
        lock (Gate) Pending.Add(task);
        _ = task.ContinueWith(done => { lock (Gate) Pending.Remove(done); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal static async Task DrainAsync()
    {
        Task all;
        lock (Gate) all = Task.WhenAll(Pending);
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(26))).ConfigureAwait(false);
    }

    internal static async Task ReportAsync(CancellationToken token, bool custom, bool skipped, InstallOutcome outcome, string appId)
    {
        bool Active()
        {
            lock (Gate) return token == lifetime.Token && Allowed();
        }
        void Note(string code)
        {
            lock (Gate)
                if (lifetime.Token == token && !suspended)
                {
                    status = code;
                    if (!custom && !skipped && Known.IsValueCreated && Known.Value.Contains(appId))
                        Delivery[appId] = code == "skipped" ? outcome.ToString() : code;
                }
        }
        try
        {
            if (!Active()) return;
            var id = Candidate(true, false, false, custom, skipped, outcome, appId);
            if (custom || skipped || Payload(appId) is not string json || id == null) { Note("skipped"); return; }
            await DeliverAsync(Client, json, Active, Note, Task.Delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { Note("error"); }
    }

    // Не повторяем запрос с потерянным ответом после начала записи тела.
    private sealed class ReportBody(string json, Func<bool> allowed) : HttpContent
    {
        private readonly byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
        internal volatile bool Started;
        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!allowed()) throw new OperationCanceledException();
            Started = true;
            return stream.WriteAsync(bytes.AsMemory(), token).AsTask();
        }
    }

    internal static async Task DeliverAsync(HttpClient client, string json, Func<bool> allowed,
        Action<string> note, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!allowed()) { note("blocked"); return; }
            using var body = new ReportBody(json, allowed);
            body.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            note("sending");
            try
            {
                using var response = await client.PostAsync("https://ven4tools.ru/api/install-stat.php", body, token).ConfigureAwait(false);
                int code = (int)response.StatusCode;
                if (code == 204) { note("ok"); return; }
                if (code is not (429 or 503) || attempt == 2 || response.Headers.RetryAfter != null)
                { note(code.ToString()); return; }
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            { note("tls"); return; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (!allowed()) { note("blocked"); return; }
                if (body.Started) { note("unknown"); return; }
                if (attempt == 2) { note("network"); return; }
            }
            note("retry");
            await wait(TimeSpan.FromSeconds(attempt == 0 ? 1 : 3), token).ConfigureAwait(false);
        }
    }
}
