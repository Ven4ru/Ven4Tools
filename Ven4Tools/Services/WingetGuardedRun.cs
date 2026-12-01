using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Запуск winget с теми же защитами, что у установки из каталога: ожидание занятого
    /// Windows Installer, сторож простоя вместо жёсткого срока, снятие остатков, ярлыки
    /// рабочего стола, повтор без прав администратора. Им пользуются обновления и импорт:
    /// раньше они запускали winget напрямую, и большое обновление обрывалось через 15 минут,
    /// а программа с установщиком «не от администратора» ставилась, но не обновлялась.
    /// Семафор установки берёт вызывающий.
    /// </summary>
    internal static class WingetGuardedRun
    {
        internal sealed record Outcome(bool Ok, bool Reboot, int ExitCode, string Reason)
        {
            /// <summary>Помешала другая установка Windows Installer: есть смысл повторить в конце.</summary>
            public bool MsiBusy => !Ok && InstallerLockGuard.IsMsiBusyFailure(Reason);
        }

        /// <summary>Обновление или установка одного пакета по полному идентификатору.</summary>
        /// <param name="verb">«upgrade» или «install».</param>
        /// <param name="token">
        /// Действует до запуска winget: начатую установку не обрывает, иначе закрытие клиента
        /// останавливало бы фоновое обновление на полпути.
        /// </param>
        public static async Task<Outcome> RunPackageAsync(
            string verb, string id, string name, IEnumerable<string> extraArgs, Action<string> log, CancellationToken token)
        {
            if (!CommandLineGuard.ValidateId(id))
                return new Outcome(false, false, -1, "недопустимый идентификатор пакета");

            var args = new List<string> { verb, "--id", id, "--exact", "--silent" };
            args.AddRange(extraArgs);
            args.AddRange(WingetArgs.Modify());
            return await RunAsync(args, log, null, token, (verb, id, name));
        }

        /// <param name="package">Один пакет: для него возможен повтор без прав администратора.</param>
        public static async Task<Outcome> RunAsync(
            IReadOnlyList<string> args, Action<string> log, TimeSpan? hardLimit, CancellationToken token,
            (string Verb, string Id, string Name)? package = null)
        {
            DesktopShortcutCleaner.Snapshot? shortcuts = null;
            using var driverPrompts = InstallerLockGuard.WatchDriverPrompts(DateTime.UtcNow, App.IsSilentRun, log);
            try
            {
                bool msiWasFree = await InstallerLockGuard.WaitForMsiFreeAsync(log, token);
                token.ThrowIfCancellationRequested();
                var startedUtc = DateTime.UtcNow;
                // Импорт идёт часами: за это время человек и сам может создать ярлык, его не трогаем.
                if (package != null && ProfileService.Current.RemoveNewDesktopShortcuts)
                    shortcuts = DesktopShortcutCleaner.Take();

                var outcome = Describe(await RunProcessAsync(args, log, hardLimit));
                if (package != null) outcome = SelfUpdateOutcome(package.Value.Id, outcome);
                if (!outcome.Ok && package is { } p && NeedsUnelevated(outcome.ExitCode)
                    && await RetryUnelevatedAsync(args, p.Verb, p.Id, p.Name, log))
                    outcome = new Outcome(true, false, 0, "");

                // За часы импорта Windows Installer мог занять кто угодно: остатки снимаем, только если прервали сами.
                if (!outcome.Ok && (package != null || outcome.ExitCode == WingetErrorMapper.StalledByClient)
                    && InstallerLockGuard.MayReleaseLeftovers(msiWasFree, outcome.Reason))
                    await InstallerLockGuard.ReleaseLeftoversAsync(startedUtc, InstallerLockGuard.LeftoverGrace, log);
                return outcome;
            }
            finally
            {
                if (shortcuts != null) DesktopShortcutCleaner.RemoveNew(shortcuts, log);
            }
        }

        internal static Outcome Describe(int exitCode)
        {
            if (exitCode == 0) return new Outcome(true, false, 0, "");
            if (WingetErrorMapper.IsSuccessWithReboot(exitCode)) return new Outcome(true, true, exitCode, "");
            return new Outcome(false, false, exitCode, exitCode == -1
                ? "winget не найден или не запустился"
                : WingetErrorMapper.MapExitCode(exitCode));
        }

        /// <summary>
        /// winget обновляет сам себя: Windows подготавливает новую версию и закрывает его с кодом
        /// «прервано», а включает её, когда он больше не запущен, — надёжнее всего после
        /// перезагрузки. Это не ошибка.
        /// </summary>
        internal static Outcome SelfUpdateOutcome(string id, Outcome outcome) =>
            outcome.ExitCode == ClosedForSelfUpdate && id.Equals("Microsoft.AppInstaller", StringComparison.OrdinalIgnoreCase)
                ? new Outcome(true, true, outcome.ExitCode, "")
                : outcome;

        private const int ClosedForSelfUpdate = unchecked((int)0x80004004);

        /// <summary>Отказ только из-за прав администратора: без них тот же winget справится.</summary>
        internal static bool NeedsUnelevated(int exitCode) =>
            exitCode == WingetErrorMapper.InstallerProhibitsElevation ||
            exitCode == WingetErrorMapper.AdminContextProhibited;

        private static async Task<bool> RetryUnelevatedAsync(
            IReadOnlyList<string> args, string verb, string id, string name, Action<string> log)
        {
            // Код выхода такого запуска не виден: итог решает версия до и после.
            var before = await InstalledAppsService.QuerySinglePackageAsync(id);
            log($"🔁 {name}: установщик не работает от имени администратора, повтор без повышения прав");
            if (!await UnelevatedWinget.RunAsync(args, verb, id, log, CancellationToken.None)) return false;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(1000);
                var after = await InstalledAppsService.QuerySinglePackageAsync(id);
                if (after.Installed && (!before.Installed || after.Version != before.Version)) return true;
            }
            return false;
        }

        private static async Task<int> RunProcessAsync(IReadOnlyList<string> args, Action<string> log, TimeSpan? hardLimit)
        {
            var psi = WingetRunner.CreateStartInfo(args);
            if (psi == null) { log("❌ winget не найден"); return -1; }

            using var process = new Process { StartInfo = psi };
            string last = "", lastError = "";
            string? lastOutput = null;
            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) lastOutput = e.Data;
                string line = CleanLine(e.Data);
                if (line.Length == 0 || line == last) return;
                last = line;
                log($"  {line}");
            };
            process.ErrorDataReceived += (_, e) =>
            {
                string line = CleanLine(e.Data);
                if (line.Length > 0) lastError = line;
            };
            try { process.Start(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.FileNotFoundException)
            {
                log("❌ winget не найден");
                return -1;
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            string? stalled = await InstallationService.WaitForWingetAsync(process, CancellationToken.None, hardLimit, () => lastOutput);
            // Остаток вывода: поток может держать потомок winget, поэтому ждём не дольше пяти секунд.
            try
            {
                using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(drain.Token);
            }
            catch (OperationCanceledException) { }

            if (stalled != null)
            {
                log($"⏱️ winget: {stalled}, процесс прерван");
                return WingetErrorMapper.StalledByClient;
            }
            if (process.ExitCode != 0 && lastError.Length > 0) log($"  [stderr] {lastError}");
            return process.ExitCode;
        }

        /// <summary>Строка вывода winget без управляющих кодов; пустая, если это полоса хода.</summary>
        internal static string CleanLine(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            // Ход рисуется возвратом каретки: настоящая строка после последнего из них.
            string text = WingetRunner.StripAnsi(raw).TrimEnd('\r');
            int carriage = text.LastIndexOf('\r');
            if (carriage >= 0) text = text.Substring(carriage + 1);
            text = FixMojibake(text.Trim());
            return text.All(c => c is '-' or '─' or '█' or '▒' or '░' or '\\' or '|' or '/' or '%' or ' ' or '.'
                                   or 'K' or 'M' or 'B' or 'G' || char.IsAsciiDigit(c))
                ? "" : text;
        }

        // Часть сообщений winget на русской Windows приходит в UTF-8, прочитанном как Latin-1
        // (та же поправка, что в WingetRunner).
        private static string FixMojibake(string s)
        {
            if (!s.Any(c => c is 'Ð' or 'Ñ') || !s.Any(c => c is >= '\u0080' and <= '\u009F')) return s;
            try
            {
                string decoded = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(s));
                return decoded.Any(c => c is >= 'Ѐ' and <= 'ӿ') ? decoded : s;
            }
            catch { return s; }
        }
    }
}
