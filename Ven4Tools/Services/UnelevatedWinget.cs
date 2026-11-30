using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

namespace Ven4Tools.Services
{
    /// <summary>
    /// winget без прав администратора и ожидание его завершения. Свой процесс узнаётся по
    /// команде и идентификатору пакета: раньше ждали и в конце завершали любой winget,
    /// запущенный позже, в том числе чужую установку и наш же запрос списка программ.
    /// </summary>
    internal static class UnelevatedWinget
    {
        private static readonly TimeSpan AppearWait = TimeSpan.FromSeconds(10);

        /// <returns>false: запустить не удалось.</returns>
        public static async Task<bool> RunAsync(
            IReadOnlyList<string> args, string verb, string id, Action<string> log, CancellationToken token)
        {
            string? exe = TrustedExecutablePaths.ResolveWinget();
            if (exe == null) return false;
            var startedUtc = DateTime.UtcNow;
            if (!UnelevatedLauncher.TryStart(exe, string.Join(" ", args.Select(AppUninstallService.QuoteArg))))
                return false;

            // Оболочке нужно время, чтобы процесс появился; быстрый мог уже и закончиться.
            var appearDeadline = DateTime.UtcNow + AppearWait;
            while (DateTime.UtcNow < appearDeadline && (await FindAsync(verb, id, startedUtc)).Count == 0)
                await Task.Delay(1000, CancellationToken.None);

            var deadline = DateTime.UtcNow + InstallationService.WingetHardLimit;
            List<int> running;
            while ((running = await FindAsync(verb, id, startedUtc)).Count > 0)
            {
                if (token.IsCancellationRequested)
                {
                    Kill(running);
                    token.ThrowIfCancellationRequested();
                }
                if (DateTime.UtcNow >= deadline)
                {
                    Kill(running);
                    log($"⏱️ Winget [{id}]: установка без прав администратора не завершилась за {InstallationService.WingetHardLimit.TotalMinutes:0} мин — процесс прерван");
                    break;
                }
                await Task.Delay(2000, CancellationToken.None);
            }
            return true;
        }

        /// <summary>Наш ли это winget: запущен после нас с той же командой и тем же пакетом.</summary>
        internal static bool IsOurs(string? commandLine, DateTime processStartUtc, string verb, string id, DateTime sinceUtc)
        {
            if (string.IsNullOrEmpty(commandLine) || processStartUtc < sinceUtc.AddSeconds(-2)) return false;
            var tokens = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim('"')).ToList();
            return tokens.Contains(verb, StringComparer.OrdinalIgnoreCase)
                && tokens.Contains(id, StringComparer.OrdinalIgnoreCase);
        }

        private static Task<List<int>> FindAsync(string verb, string id, DateTime sinceUtc) => Task.Run(() =>
        {
            var found = new List<int>();
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine, CreationDate FROM Win32_Process WHERE Name = 'winget.exe'");
                foreach (ManagementObject mo in searcher.Get())
                {
                    using (mo)
                    {
                        if (mo["CreationDate"] is not string created) continue;
                        var started = ManagementDateTimeConverter.ToDateTime(created).ToUniversalTime();
                        if (IsOurs(mo["CommandLine"] as string, started, verb, id, sinceUtc))
                            found.Add(Convert.ToInt32(mo["ProcessId"]));
                    }
                }
            }
            catch (Exception ex) { AppLogger.Write($"[UnelevatedWinget] Список процессов winget: {ex.Message}"); }
            return found;
        });

        private static void Kill(List<int> pids)
        {
            foreach (int pid in pids)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }
    }
}
