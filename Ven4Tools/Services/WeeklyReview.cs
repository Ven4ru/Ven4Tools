using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ven4Tools.Services;

internal sealed record WeeklyReview(bool Enabled = false, int Day = 0, int Hour = 10,
    DateTime? Due = null, DateTime? LastRun = null, long? FreeBytes = null,
    int Pending = 0, int Failures = 0, string? ReadKey = null, string? DiskResult = null, bool CheckDisks = true,
    int Days = 0, int Minute = 0, bool CheckStartup = false, bool CheckUpdates = false,
    int? StartupCount = null, int? UpdateCount = null)
{
    private static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools", "weekly-review.json");

    internal DateTime Next(DateTime now)
    {
        int weekday = ((int)now.DayOfWeek + 6) % 7;
        int mask = Days == 0 ? 1 << Day : Days;
        for (int i = 0; i <= 7; i++)
        {
            if ((mask & (1 << ((weekday + i) % 7))) == 0) continue;
            var slot = now.Date.AddDays(i).AddHours(Hour).AddMinutes(Minute);
            if (slot > now) return slot;
        }
        throw new InvalidOperationException();
    }

    internal WeeklyReview Configure(bool enabled, int day, int hour, DateTime now, int days = 0, int minute = 0)
    {
        var changed = this with { Enabled = enabled, Day = day, Hour = hour, Days = days, Minute = minute };
        return changed with { Due = enabled ? changed.Next(now) : null };
    }

    internal static WeeklyReview Read()
    {
        try
        {
            if (File.Exists(FileName) && new FileInfo(FileName).Length < 16384 &&
                JsonSerializer.Deserialize<WeeklyReview>(File.ReadAllText(FileName)) is
                { Day: >= 0 and <= 6, Hour: >= 0 and <= 23, Days: >= 0 and <= 127, Minute: >= 0 and <= 59 } value) return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal bool Save()
    {
        string temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, FileName, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return false;
        }
    }

    private static bool _running;
    internal static async Task<bool> RunAsync(bool manual, bool? checkDisks = null, bool? startup = null, bool? updates = null)
    {
        if (_running) return false;
        var previous = Read();
        if (!manual && !(previous.Enabled && previous.Due <= DateTime.Now)) return false;
        _running = true;
        try
        {
            var history = await InstallHistoryService.Instance.GetHistoryAsync();
            string? health = null;
            if (checkDisks ?? previous.CheckDisks)
            {
                try
                {
                    var disks = await DiskHealthService.ReadAsync();
                    health = disks.Count == 0 ? Tr("Данные о состоянии дисков недоступны") :
                        string.Join(Environment.NewLine, disks.Take(12).Select(d => DiskHealthFormat.Title(d) + " · " + DiskHealthVerdict.Evaluate(d).Label));
                }
                catch (Exception ex)
                {
                    AppLogger.Write(ex, "WeeklyReview");
                    health = Tr("Не удалось получить данные SMART");
                }
            }
            int? startupCount = null, updateCount = null;
            if (startup ?? previous.CheckStartup)
            {
                try { startupCount = (await StartupItemsService.ListAsync()).Count(entry => entry.Enabled); }
                catch (Exception ex) { AppLogger.Write(ex, "WeeklyReview"); startupCount = -1; }
            }
            if (updates ?? previous.CheckUpdates)
            {
                updateCount = -1;
                try
                {
                    if (!ProfileService.Current.ParanoidMode && !OfflineService.IsOffline &&
                        await AvailableUpdates.RefreshIfStaleAsync()) updateCount = AvailableUpdates.Count;
                }
                catch (Exception ex) { AppLogger.Write(ex, "WeeklyReview"); }
            }
            var now = DateTime.Now;
            var current = Read();
            if (!manual && !(current.Enabled && current.Due <= now)) return false;
            long? free = null;
            try { free = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var result = current with
            {
                Due = current.Enabled ? current.Next(now) : null,
                StartupCount = startupCount, UpdateCount = updateCount,
                LastRun = now, FreeBytes = free, DiskResult = health,
                Pending = PendingInstallQueue.Default.Peek(DateTime.UtcNow)?.AppIds.Count ?? 0,
                Failures = history.Count(x => !x.Success && x.InstalledAt.ToLocalTime() >= now.AddDays(-7))
            };
            if (!result.Save()) return false;
            NoticeHistory.Default.Add(Tr("Готов отчёт о состоянии компьютера"),
                Tr($"В очереди: {result.Pending} · Ошибок за неделю: {result.Failures}"));
            return true;
        }
        finally { _running = false; }
    }
}
