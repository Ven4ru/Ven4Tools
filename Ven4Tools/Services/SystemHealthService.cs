using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Ven4Tools.Services
{
    internal enum RebootCategory
    {
        Bsod,
        FastStartupFailure,
        PossiblePowerLoss
    }

    internal sealed class RebootEvent
    {
        public DateTime TimeCreated { get; init; }
        public int BugcheckCode { get; init; }
        public bool HasFastStartupFailureNearby { get; init; }
        public bool HasCleanShutdownNearby { get; init; }
    }

    /// <summary>
    /// Классифицирует событие Kernel-Power ID 41 («нештатное завершение
    /// работы»). Порядок проверок важен: настоящий BSOD (BugcheckCode ≠ 0)
    /// всегда побеждает сбой резюме Fast Startup, даже если оба признака
    /// присутствуют одновременно.
    /// </summary>
    internal static class RebootClassifier
    {
        public static RebootCategory? Classify(RebootEvent evt)
        {
            if (evt.HasCleanShutdownNearby) return null;
            if (evt.BugcheckCode != 0) return RebootCategory.Bsod;
            if (evt.HasFastStartupFailureNearby) return RebootCategory.FastStartupFailure;
            return RebootCategory.PossiblePowerLoss;
        }
    }

    internal sealed class RebootDiagnosis
    {
        public required DateTime TimeCreated { get; init; }
        public required RebootCategory Category { get; init; }
        public required string Summary { get; init; }
        public required string RawDetails { get; init; }

        /// <summary>Подробности синего экрана (только для <see cref="RebootCategory.Bsod"/>): код, параметры, дамп.</summary>
        public Diagnostics.BugCheckDetails? BugCheck { get; init; }
    }

    internal enum DiskHealth { Healthy, Warning, Unhealthy, Unknown }

    internal sealed class DiskHealthInfo
    {
        public required string Name { get; init; }
        public required DiskHealth Health { get; init; }
    }

    internal sealed class WindowsUpdateFailure
    {
        public required DateTime TimeCreated { get; init; }
        public required string Message { get; init; }
    }

    internal sealed class HardwareEventsSummary
    {
        public required int WheaCount { get; init; }
        public required int DisplayDriverCrashCount { get; init; }
        public required List<string> RawEntries { get; init; }
    }

    /// <summary>Снимок нужных полей EventRecord, снятый до Dispose — сам EventRecord
    /// за пределы метода чтения не выносится (IDisposable, повторное чтение после
    /// Dispose кидает ObjectDisposedException).</summary>
    internal sealed class EventRecordSnapshot
    {
        public required DateTime TimeCreated { get; init; }
        public required IReadOnlyDictionary<string, string> Data { get; init; }
        public required string Message { get; init; }
    }

    internal static class SystemHealthService
    {
        private static readonly TimeSpan LookbackWindow = TimeSpan.FromDays(7);
        private const int BootCorrelationWindowSeconds = 120;

        public static Task<List<RebootDiagnosis>> GetRebootHistoryAsync() =>
            Task.Run(() =>
            {
                var cutoff = DateTime.Now - LookbackWindow;
                var power41  = QueryEvents("System", "Microsoft-Windows-Kernel-Power", 41, cutoff);
                var boot29   = QueryEvents("System", "Microsoft-Windows-Kernel-Boot", 29, cutoff);
                var clean6006 = QueryEvents("System", "EventLog", 6006, cutoff);
                // Отчёты о синем экране (событие 1001): параметры 1–4 и путь к дампу.
                var werReports = Diagnostics.BugCheckService.GetWerReports(cutoff);
                var usedReports = new HashSet<Diagnostics.WerBugCheckReport>();

                var results = new List<RebootDiagnosis>();
                foreach (var p41 in power41)
                {
                    // BugcheckCode в событии — UInt32: коды вида 0xC000021A не влезают в
                    // int, и int.TryParse молча давал 0 — настоящий BSOD уходил в
                    // «возможна потеря питания».
                    uint bugcheckRaw = 0;
                    if (p41.Data.TryGetValue("BugcheckCode", out var codeStr))
                        uint.TryParse(codeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out bugcheckRaw);
                    // Отчёт 1001 рядом по времени. Бывает, что событие 41 записано без кода
                    // (BugcheckCode=0), а отчёт о синем экране есть, — тогда код берём из
                    // отчёта: иначе один сбой показался бы дважды, как «потеря питания» и как BSOD.
                    var report = Diagnostics.BugCheckService.FindMatchingReport(p41.TimeCreated, bugcheckRaw, werReports);
                    if (bugcheckRaw == 0 && report != null) bugcheckRaw = report.Code;
                    int bugcheckCode = unchecked((int)bugcheckRaw);

                    var evt = new RebootEvent
                    {
                        TimeCreated = p41.TimeCreated,
                        BugcheckCode = bugcheckCode,
                        HasFastStartupFailureNearby = boot29.Any(b =>
                            Math.Abs((b.TimeCreated - p41.TimeCreated).TotalSeconds) <= BootCorrelationWindowSeconds),
                        HasCleanShutdownNearby = clean6006.Any(c =>
                            Math.Abs((c.TimeCreated - p41.TimeCreated).TotalSeconds) <= BootCorrelationWindowSeconds)
                    };

                    var category = RebootClassifier.Classify(evt);
                    if (category == null) continue;

                    Diagnostics.BugCheckDetails? bugCheck = null;
                    if (category == RebootCategory.Bsod)
                    {
                        if (report != null) usedReports.Add(report);
                        var kpParams = Diagnostics.BugCheckService.ParseKernelPowerParameters(p41.Data);
                        bugCheck = new Diagnostics.BugCheckDetails
                        {
                            Code = bugcheckRaw,
                            // Отчёт 1001 пишет параметры в исходном виде — он точнее; без него
                            // берём то, что сохранило событие 41.
                            Parameters = report?.Parameters.Count == 4 ? report.Parameters : kpParams,
                            DumpPath = report?.DumpPath
                        };
                    }

                    results.Add(new RebootDiagnosis
                    {
                        TimeCreated = evt.TimeCreated,
                        Category = category.Value,
                        Summary = BuildSummary(category.Value),
                        RawDetails = $"BugcheckCode={bugcheckRaw}; " +
                                     $"СбойБыстрогоЗапускаРядом={evt.HasFastStartupFailureNearby}; " +
                                     p41.Message,
                        BugCheck = bugCheck
                    });
                }

                // Синий экран, после которого Windows успела записать отчёт 1001, но событие 41
                // не появилось (или пришло без кода), иначе пропал бы из истории совсем.
                foreach (var report in werReports)
                {
                    if (usedReports.Contains(report)) continue;
                    if (results.Any(r => r.Category == RebootCategory.Bsod
                                         && (r.TimeCreated - report.TimeCreated).Duration() <= Diagnostics.BugCheckService.ReportCorrelationWindow))
                        continue;
                    results.Add(new RebootDiagnosis
                    {
                        TimeCreated = report.TimeCreated,
                        Category = RebootCategory.Bsod,
                        Summary = BuildSummary(RebootCategory.Bsod),
                        RawDetails = $"BugcheckCode={report.Code}; источник — отчёт об ошибке (событие 1001)",
                        BugCheck = new Diagnostics.BugCheckDetails
                        {
                            Code = report.Code,
                            Parameters = report.Parameters,
                            DumpPath = report.DumpPath
                        }
                    });
                }
                return results.OrderByDescending(r => r.TimeCreated).ToList();
            });

        private static string BuildSummary(RebootCategory category) => category switch
        {
            RebootCategory.Bsod =>
                "Настоящий сбой системы (BSOD) — Windows зафиксировала критическую ошибку ядра.",
            RebootCategory.FastStartupFailure =>
                "Не удалось восстановиться из «Быстрого запуска» — Windows перешла на полную холодную загрузку. Само завершение работы прошло штатно.",
            RebootCategory.PossiblePowerLoss =>
                "Возможна потеря питания или аппаратное зависание — точная причина по журналу событий не определяется.",
            _ => "Неизвестная категория"
        };

        private static int _readFailures;

        /// <summary>Сколько раз источник не прочитался: пустой ответ тогда не значит «всё в порядке».</summary>
        internal static int ReadFailures => System.Threading.Volatile.Read(ref _readFailures);

        internal static void NoteReadFailure() => System.Threading.Interlocked.Increment(ref _readFailures);

        public static Task<List<DiskHealthInfo>> GetDiskHealthAsync() =>
            Task.Run(() =>
            {
                var list = new List<DiskHealthInfo>();
                try
                {
                    var scope = new ManagementScope(@"root\Microsoft\Windows\Storage");
                    using var searcher = new ManagementObjectSearcher(scope,
                        new ObjectQuery("SELECT FriendlyName, HealthStatus FROM MSFT_PhysicalDisk")).WithTimeout();
                    foreach (ManagementObject disk in searcher.Get())
                    {
                        using (disk)
                        {
                            ushort status = disk["HealthStatus"] != null
                                ? Convert.ToUInt16(disk["HealthStatus"]) : (ushort)5;
                            list.Add(new DiskHealthInfo
                            {
                                Name = disk["FriendlyName"]?.ToString() ?? "Диск",
                                Health = status switch
                                {
                                    0 => DiskHealth.Healthy,
                                    1 => DiskHealth.Warning,
                                    2 => DiskHealth.Unhealthy,
                                    _ => DiskHealth.Unknown
                                }
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Write(ex, "SystemHealthService.GetDiskHealthAsync");
                    NoteReadFailure();
                }
                return list;
            });

        public static Task<List<WindowsUpdateFailure>> GetWindowsUpdateFailuresAsync() =>
            Task.Run(() =>
            {
                var cutoff = DateTime.Now - LookbackWindow;
                return QueryEvents("System", "Microsoft-Windows-WindowsUpdateClient", 20, cutoff)
                    .Select(e => new WindowsUpdateFailure { TimeCreated = e.TimeCreated, Message = e.Message })
                    .OrderByDescending(f => f.TimeCreated)
                    .ToList();
            });

        public static Task<HardwareEventsSummary> GetHardwareEventsAsync() =>
            Task.Run(() =>
            {
                var cutoff = DateTime.Now - LookbackWindow;
                var whea = QueryEvents("System", "Microsoft-Windows-WHEA-Logger", null, cutoff);
                var tdr  = QueryEvents("System", null, 4101, cutoff);

                // Сортировка по времени события, а не по готовой строке: строка начинается
                // с даты в формате культуры («dd.MM.yyyy»), и её лексикографический порядок
                // идёт по дню месяца, а не по хронологии.
                var raw = whea.Select(e => (e.TimeCreated, Text: $"{e.TimeCreated:g} — аппаратная ошибка (WHEA): {e.Message}"))
                    .Concat(tdr.Select(e => (e.TimeCreated, Text: $"{e.TimeCreated:g} — сбой видеодрайвера (TDR): {e.Message}")))
                    .OrderByDescending(r => r.TimeCreated)
                    .Select(r => r.Text)
                    .ToList();

                return new HardwareEventsSummary
                {
                    WheaCount = whea.Count,
                    DisplayDriverCrashCount = tdr.Count,
                    RawEntries = raw
                };
            });

        public static bool? IsFastStartupEnabled()
        {
            try
            {
                // Без гибернации «Быстрый запуск» не работает, а DisableFastStartupAsync
                // выключает именно её (`powercfg /h off`), не трогая HiberbootEnabled. Раньше
                // смотрели только HiberbootEnabled — он оставался 1, и кнопка «Отключить
                // быстрый запуск» появлялась снова, пока в журнале были сбои Kernel-Boot 29.
                using (var power = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power"))
                    if (power?.GetValue("HibernateEnabled") is { } hibernate && Convert.ToInt32(hibernate) == 0)
                        return false;
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Session Manager\Power");
                var value = key?.GetValue("HiberbootEnabled");
                return value != null ? Convert.ToInt32(value) != 0 : null;
            }
            catch (Exception ex)
            {
                AppLogger.Write(ex, "SystemHealthService.IsFastStartupEnabled");
                return null;
            }
        }

        public static async Task DisableFastStartupAsync()
        {
            var psi = new ProcessStartInfo
            {
                FileName = TrustedExecutablePaths.PowerCfgExe,
                Arguments = "/h off",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi) ?? throw new Exception("Не удалось запустить powercfg");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await stdoutTask;
            string err = await stderrTask;
            if (process.ExitCode != 0)
                throw new Exception($"powercfg завершился с ошибкой {process.ExitCode}: {err}");
        }

        public static async Task ClearWindowsUpdateCacheAsync()
        {
            // Остановка служб и удаление Download посреди установки или фоновой загрузки
            // обновлений оборвали бы её на середине.
            if (WindowsUpdate.WindowsUpdateService.IsWindowsUpdateBusy)
                throw new InvalidOperationException("Идёт операция с обновлениями Windows — кэш не очищен");
            // Обратно запускаем только то, что работало: отключённую или остановленную
            // пользователем службу очистка поднимать не должна (как в WindowsUpdateResetService).
            bool wuWasRunning = IsServiceRunning("wuauserv");
            bool bitsWasRunning = IsServiceRunning("bits");
            await RunNetAsync("stop", "wuauserv");
            await RunNetAsync("stop", "bits");
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");
                if (Directory.Exists(dir))
                {
                    // Не только файлы верхнего уровня: основную часть кэша WUA хранит в
                    // подкаталогах (по одному на пакет), и Directory.GetFiles без них
                    // «очищал» почти пустой набор и рапортовал успех.
                    var files = Directory.GetFileSystemEntries(dir);
                    int deleted = 0;
                    foreach (var file in files)
                    {
                        try
                        {
                            // Ссылку-каталог удаляем как ссылку, не заходя внутрь.
                            var attributes = File.GetAttributes(file);
                            if (attributes.HasFlag(FileAttributes.Directory) &&
                                !attributes.HasFlag(FileAttributes.ReparsePoint))
                                Directory.Delete(file, recursive: true);
                            else if (attributes.HasFlag(FileAttributes.Directory))
                                Directory.Delete(file);
                            else
                                File.Delete(file);
                            deleted++;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Write(ex, $"SystemHealthService.ClearWindowsUpdateCacheAsync: не удалось удалить {file}");
                        }
                    }
                    // Ни один файл не удалился при непустом каталоге — обычно значит,
                    // что службы не остановились (см. RunNetAsync — он не бросает
                    // исключение на "уже остановлена", только на реальный сбой это
                    // и всплывёт: файлы останутся залоченными). Даём знать вызывающему,
                    // а не молча "успешно очистили ничего".
                    if (files.Length > 0 && deleted == 0)
                        throw new Exception("Не удалось удалить ни одного файла кэша — возможно, службы Windows Update не остановились");
                }
            }
            finally
            {
                if (bitsWasRunning) await RunNetAsync("start", "bits");
                if (wuWasRunning) await RunNetAsync("start", "wuauserv");
            }
        }

        private static bool IsServiceRunning(string name)
        {
            try
            {
                using var sc = new System.ServiceProcess.ServiceController(name);
                return sc.Status != System.ServiceProcess.ServiceControllerStatus.Stopped;
            }
            // Не удалось узнать — считаем, что работала: лучше поднять лишний раз, чем оставить WU выключенным.
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }

        private static async Task RunNetAsync(string action, string service)
        {
            var psi = new ProcessStartInfo
            {
                FileName = TrustedExecutablePaths.NetExe,
                Arguments = $"{action} {service}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi) ?? throw new Exception("Не удалось запустить net.exe");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await stdoutTask;
            string err = await stderrTask;
            // net.exe возвращает ненулевой код и в безобидных случаях (служба уже
            // остановлена/запущена) — не бросаем исключение здесь (в отличие от
            // RunPowerCfgAsync), просто логируем. Настоящий сбой (нет прав и т.п.)
            // всё равно не останется незамеченным: ClearWindowsUpdateCacheAsync
            // выше бросит исключение, если из-за незакрытых хендлов не удалится
            // ни один файл кэша.
            if (process.ExitCode != 0)
                AppLogger.Write($"[SystemHealthService] net {action} {service} завершился с кодом {process.ExitCode}: {err}");
        }

        /// <summary>internal — им же читает события разбор синих экранов (Diagnostics.BugCheckService).</summary>
        internal static List<EventRecordSnapshot> QueryEvents(
            string logName, string? providerName, int? eventId, DateTime cutoff)
        {
            var conditions = new List<string>();
            if (providerName != null) conditions.Add($"Provider[@Name='{providerName}']");
            if (eventId != null) conditions.Add($"EventID={eventId}");
            string filter = conditions.Count > 0
                ? $"*[System[{string.Join(" and ", conditions)}]]"
                : "*";

            var results = new List<EventRecordSnapshot>();
            try
            {
                var query = new EventLogQuery(logName, PathType.LogName, filter) { ReverseDirection = true };
                using var reader = new EventLogReader(query);
                while (reader.ReadEvent() is EventRecord record)
                {
                    using (record)
                    {
                        if (record.TimeCreated == null || record.TimeCreated.Value < cutoff) break;

                        string message;
                        try { message = record.FormatDescription() ?? ""; } catch { message = ""; }

                        results.Add(new EventRecordSnapshot
                        {
                            TimeCreated = record.TimeCreated.Value,
                            Data = ExtractEventData(record),
                            Message = message
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Write(ex, $"SystemHealthService.QueryEvents({logName}, {providerName}, {eventId})");
                // Остальные журналы — подробности к находкам, без них проверка всё равно полная.
                if (logName == "System") NoteReadFailure();
            }
            return results;
        }

        private static Dictionary<string, string> ExtractEventData(EventRecord record)
        {
            var dict = new Dictionary<string, string>();
            try
            {
                var xml = System.Xml.Linq.XElement.Parse(record.ToXml());
                System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
                foreach (var data in xml.Descendants(ns + "Data"))
                {
                    var name = data.Attribute("Name")?.Value;
                    if (name != null) dict[name] = data.Value;
                }
                // Часть событий (например UserPnp 20001 — установка драйвера) кладёт поля не
                // в EventData, а в UserData: там свои элементы без атрибута Name. Берём их
                // «листья» по имени элемента, не перетирая одноимённые поля из EventData.
                var userData = xml.Element(ns + "UserData");
                if (userData != null)
                {
                    foreach (var leaf in userData.Descendants().Where(d => !d.HasElements))
                        dict.TryAdd(leaf.Name.LocalName, leaf.Value);
                }
            }
            catch { /* не удалось разобрать XML события — возвращаем то, что успели собрать */ }
            return dict;
        }
    }
}
