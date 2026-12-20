// Services/WindowsCetUpdate.cs
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Ven4Tools.Launcher.Services
{
    /// <summary>
    /// Обновление Windows 10, после которого работает обычный Ven4Tools (с CET). Только
    /// для сборки лаунчера «для Windows 10 без обновлений» и только с явного согласия
    /// человека (окно WindowsUpdateOfferWindow).
    ///
    /// Какое обновление. Среда .NET 10 при включённом теневом стеке требует QueueUserAPC2
    /// со «специальным APC» (см. <see cref="WindowsCetSupport"/>). Обновления Windows 10
    /// накопительные: годится любое не старше исправившего, отдельного маленького
    /// исправления нет. Берётся проверенное — KB5066791 (октябрь 2025, сборка 19045.6456,
    /// последнее накопительное обновление Windows 10 22H2 без ESU; 21H2 получает ту же
    /// сборку 19044.6456 тем же файлом). Проверено на 19045.2965 → 19045.6456: обычный
    /// клиент 7.0 работает. Пакет .msu уже содержит нужный стек обслуживания.
    ///
    /// Откуда: только каталог Центра обновления Microsoft по HTTPS, точный адрес файла.
    /// Скачанный файл сверяется с SHA256 (вшит сюда, посчитан по файлу, SHA1 которого
    /// совпадает с именем файла в каталоге) и с подписью Authenticode «Microsoft
    /// Corporation». Ставится штатным wusa.exe /quiet /norestart с запросом прав
    /// администратора; файл держится открытым на запись-запрет до конца установки.
    /// </summary>
    internal static class WindowsCetUpdate
    {
        public const string KbNumber = "KB5066791";
        public const string ResultBuild = "19045.6456";

        public const string DownloadUrl =
            "https://catalog.s.download.windowsupdate.com/c/msdownload/update/software/secu/2025/10/" +
            "windows10.0-kb5066791-x64_3210d264091be5effb3253d05397c4daefba44c8.msu";

        public const string Sha256 = "f4966ede59dbb8e8ab1037e6d1342b713aeca698c3bc139feb878c3f5711e5ea";
        public const long SizeBytes = 765_104_062;

        /// <summary>Сколько нужно свободного места на системном диске (распаковка и установка).</summary>
        public const long RequiredSystemFreeBytes = 10L * 1024 * 1024 * 1024;

        /// <summary>Ключ запуска лаунчера после перезагрузки (запись Run текущего пользователя).</summary>
        public const string AfterUpdateSwitch = "--after-windows-update";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunAfterUpdateValue = "Ven4ToolsAfterWindowsUpdate";

        // Коды wusa.exe.
        private const int ExitRebootRequired = 3010;                    // ERROR_SUCCESS_REBOOT_REQUIRED
        private const int ExitAlreadyInstalled = unchecked((int)0x00240006); // WU_S_ALREADY_INSTALLED
        private const int ExitNotApplicable = unchecked((int)0x80240017);    // WU_E_NOT_APPLICABLE
        private const int ExitServiceDisabled = unchecked((int)0x80070422);  // служба отключена
        private const int ErrorCancelled = 1223;                         // UAC: «Нет»

        /// <summary>Итог установки обновления.</summary>
        internal enum Outcome { Installed, Failed, Cancelled }

        internal sealed record Result(Outcome Outcome, string Message);

        /// <summary>
        /// Почему обновление заведомо не встанет (null — препятствий не видно). Проверяется
        /// до скачивания, чтобы не гонять 730 МБ впустую.
        /// </summary>
        public static string? FindObstacle()
        {
            if (!Environment.Is64BitOperatingSystem)
                return "обновление подготовлено только для 64-разрядной Windows";

            var (build, _) = WindowsCetSupport.ReadCurrent();
            if (build != 19045)
                return $"для сборки Windows {build} готового пакета нет — нужен Центр обновления Windows";

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\wuauserv");
                if (key?.GetValue("Start") is int start && start == 4)
                    return "служба «Центр обновления Windows» отключена";
            }
            catch { /* не прочиталось — пусть решит сама установка */ }

            try
            {
                string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
                long free = new DriveInfo(systemRoot).AvailableFreeSpace;
                if (free < RequiredSystemFreeBytes)
                    return $"на диске {systemRoot.TrimEnd('\\')} свободно {free / 1024 / 1024 / 1024} ГБ, нужно не меньше {RequiredSystemFreeBytes / 1024 / 1024 / 1024} ГБ";
            }
            catch { /* размер не узнали — не мешаем */ }

            return null;
        }

        /// <summary>Папка для пакета: данные лаунчера текущего пользователя.</summary>
        public static string PackagePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "Launcher", "windows-update", $"windows10.0-{KbNumber.ToLowerInvariant()}-x64.msu");

        /// <summary>
        /// Скачивает пакет (с докачкой, если файл уже частично есть) и проверяет SHA256 и
        /// подпись Microsoft. Возвращает путь к проверенному файлу; при отказе — исключение
        /// с понятным текстом.
        /// </summary>
        public static async Task<string> DownloadAndVerifyAsync(IProgress<(long Done, long Total)> progress, CancellationToken ct)
        {
            string path = PackagePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            if (!(File.Exists(path) && new FileInfo(path).Length == SizeBytes && await HashMatchesAsync(path, ct)))
            {
                using var http = LauncherHttp.CreateClient(Timeout.InfiniteTimeSpan);
                long existing = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (existing >= SizeBytes) { File.Delete(path); existing = 0; }

                using var request = new HttpRequestMessage(HttpMethod.Get, DownloadUrl);
                if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (existing > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    existing = 0; // сервер не докачивает — с начала
                response.EnsureSuccessStatusCode();

                // Перенаправление на другой хост не принимается: только каталог Microsoft.
                var finalUri = response.RequestMessage?.RequestUri;
                if (finalUri == null || finalUri.Scheme != Uri.UriSchemeHttps ||
                    !finalUri.Host.EndsWith(".download.windowsupdate.com", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("сервер обновлений перенаправил загрузку на неизвестный адрес");

                await using (var file = new FileStream(path, existing > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                await using (var body = await response.Content.ReadAsStreamAsync(ct))
                {
                    var buffer = new byte[1 << 20];
                    long done = existing;
                    int read;
                    while ((read = await body.ReadAsync(buffer, ct)) > 0)
                    {
                        if (done + read > SizeBytes) throw new InvalidOperationException("пакет больше ожидаемого — загрузка остановлена");
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                        done += read;
                        progress.Report((done, SizeBytes));
                    }
                }

                if (new FileInfo(path).Length != SizeBytes || !await HashMatchesAsync(path, ct))
                {
                    TryDelete(path);
                    throw new InvalidOperationException("скачанный пакет не совпал с ожидаемым (SHA256) — файл удалён");
                }
            }

            if (!Ven4Tools.Shared.AuthenticodeVerifier.IsSignedByMicrosoft(path, out string signError))
            {
                TryDelete(path);
                throw new InvalidOperationException($"у пакета нет действительной подписи Microsoft ({signError})");
            }
            return path;
        }

        private static async Task<bool> HashMatchesAsync(string path, CancellationToken ct)
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = await SHA256.HashDataAsync(fs, ct);
            return string.Equals(Convert.ToHexString(hash), Sha256, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Ставит проверенный пакет через wusa.exe (запрос прав администратора). Пока идёт
        /// установка, файл открыт без права записи и удаления для других процессов.
        /// </summary>
        public static async Task<Result> InstallAsync(string verifiedPath, CancellationToken ct)
        {
            using var hold = new FileStream(verifiedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await HashMatchesAsync(verifiedPath, ct))
                return new Result(Outcome.Failed, "пакет обновления изменился после проверки — установка отменена");

            string wusa = Path.Combine(Environment.SystemDirectory, "wusa.exe");
            var psi = new ProcessStartInfo(wusa, $"\"{verifiedPath}\" /quiet /norestart")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            Process? process;
            try
            {
                process = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return new Result(Outcome.Cancelled, "права администратора не выданы — обновление Windows не установлено");
            }
            if (process == null)
                return new Result(Outcome.Failed, "не удалось запустить установщик обновлений Windows (wusa.exe)");

            using (process)
            {
                await process.WaitForExitAsync(ct);
                return Describe(process.ExitCode);
            }
        }

        /// <summary>Код wusa.exe → итог. Чистая функция — покрыта unit-тестами.</summary>
        internal static Result Describe(int exitCode) => exitCode switch
        {
            0 or ExitRebootRequired => new Result(Outcome.Installed, "обновление установлено, нужна перезагрузка"),
            ExitAlreadyInstalled => new Result(Outcome.Installed, "обновление уже установлено, нужна перезагрузка"),
            ExitNotApplicable => new Result(Outcome.Failed, "обновление не подходит к этой Windows"),
            ExitServiceDisabled => new Result(Outcome.Failed, "служба «Центр обновления Windows» отключена"),
            ErrorCancelled => new Result(Outcome.Cancelled, "установка обновления отменена"),
            _ => new Result(Outcome.Failed, $"установщик обновлений Windows завершился с кодом 0x{exitCode:X8}"),
        };

        /// <summary>
        /// Запустить лаунчер после перезагрузки (продолжение установки) и отметить время,
        /// когда обновление встало. Не RunOnce: Explorer обрабатывает RunOnce и без
        /// перезагрузки (проверено в ВМ — запись сработала через пару минут, во время
        /// установки компонентов), и продолжение после настоящей перезагрузки терялось.
        /// Запись в Run снимает сам лаунчер, когда видит, что перезагрузка была
        /// (<see cref="RebootedSincePending"/>).
        /// </summary>
        public static void ScheduleLauncherAfterReboot()
        {
            string exe = Environment.ProcessPath ?? LauncherInstallation.GetCurrentExePath();
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.SetValue(RunAfterUpdateValue, $"\"{exe}\" {AfterUpdateSwitch}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PendingMarkerPath)!);
                File.WriteAllText(PendingMarkerPath, DateTime.UtcNow.ToString("O"));
            }
            catch { /* без отметки остаётся запись автозапуска */ }
        }

        private static string PendingMarkerPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "Launcher", "windows-update-pending.txt");

        /// <summary>Обновление Windows установлено лаунчером и ждёт перезагрузки.</summary>
        public static bool RebootPending => File.Exists(PendingMarkerPath);

        /// <summary>
        /// Была ли перезагрузка после установки обновления: система загружена позже, чем
        /// записана отметка. Нечитаемая отметка — «была» (иначе продолжение не наступит).
        /// </summary>
        public static bool RebootedSincePending
        {
            get
            {
                try
                {
                    var marked = DateTime.Parse(File.ReadAllText(PendingMarkerPath).Trim(),
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                    return RebootedAfter(marked, DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64));
                }
                catch
                {
                    return true;
                }
            }
        }

        /// <summary>Чистая функция: загрузка системы (сейчас минус время работы) позже отметки.</summary>
        internal static bool RebootedAfter(DateTime markedUtc, DateTime nowUtc, TimeSpan uptime) =>
            nowUtc - uptime > markedUtc;

        /// <summary>Снять отметку, запись автозапуска и пакет — после перезагрузки.</summary>
        public static void ClearPending()
        {
            TryDelete(PendingMarkerPath);
            TryDelete(PackagePath);
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                key?.DeleteValue(RunAfterUpdateValue, throwOnMissingValue: false);
            }
            catch { /* запись осталась — следующий запуск без отметки её не тронет, вреда нет */ }
        }

        /// <summary>Перезагрузка компьютера (по кнопке человека).</summary>
        public static void Restart()
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r /t 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* остаток в данных лаунчера не мешает */ }
        }

        // Отметка «предложение уже было» — чтобы не показывать окно при каждом запуске.
        private static string OfferMarkerPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "Launcher", "windows-update-offer.txt");

        public static bool OfferAlreadyAnswered => File.Exists(OfferMarkerPath);

        public static void RememberOfferAnswer(string answer)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(OfferMarkerPath)!);
                File.WriteAllText(OfferMarkerPath, $"{DateTime.UtcNow:O} {answer}");
            }
            catch { /* не записалось — предложение просто повторится */ }
        }
    }
}
