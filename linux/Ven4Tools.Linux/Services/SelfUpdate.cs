using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Ven4Tools.Linux.Services;

// Автообновление самой программы через выпуски GitHub (теги linux-v*).
// Проверка подлинности и выбор файла — в LinuxReleaseLogic; здесь сеть и установка.
public static class SelfUpdate
{
    private const string ReleasesApi = "https://api.github.com/repos/Ven4ru/Ven4Tools/releases?per_page=50";
    private const string PackagedExe = "/opt/ven4tools/ven4tools";
    private const long MaxPackageSize = 400L * 1024 * 1024;
    private const long MaxSumsSize = 64 * 1024;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(15),
        DefaultRequestHeaders =
        {
            { "User-Agent", "Ven4Tools-Linux" },
            { "Accept", "application/vnd.github+json" },
        }
    };

    public static Version Current =>
        LinuxReleaseLogic.Normalize(typeof(SelfUpdate).Assembly.GetName().Version ?? new Version(0, 0, 0));

    public static string? ExePath => Environment.ProcessPath;

    public static async Task<LinuxRelease?> CheckAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var json = await Http.GetStringAsync(ReleasesApi, cts.Token);
        return LinuxReleaseLogic.PickLatest(json, Current);
    }

    public static async Task<InstallKind> DetectKindAsync()
    {
        var exe = ExePath;
        if (exe is null) return InstallKind.Managed;
        if (exe == PackagedExe)
        {
            if (await OwnedBy("dpkg-query", "-S")) return InstallKind.Deb;
            if (await OwnedBy("pacman", "-Qo")) return InstallKind.Managed;
            if (await OwnedBy("rpm", "-qf")) return InstallKind.Rpm;
            return InstallKind.Managed;
        }
        return CanWrite(Path.GetDirectoryName(exe)!) ? InstallKind.Portable : InstallKind.Managed;
    }

    private static async Task<bool> OwnedBy(string tool, string flag)
    {
        if (!Shell.Exists(tool)) return false;
        try { return (await Shell.RunAsync(tool, new[] { flag, PackagedExe })).Code == 0; }
        catch { return false; }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".ven4tools-write-" + Path.GetRandomFileName());
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    // Скачивает файл выпуска для этого способа установки и проверяет его по подписанному
    // SHA256SUMS. Возвращает путь к проверенному файлу или null (причина — в журнале).
    public static async Task<string?> DownloadAsync(LinuxRelease release, InstallKind kind, Action<string> log)
    {
        var asset = LinuxReleaseLogic.AssetName(kind, release.Version);
        if (!release.Assets.TryGetValue(asset, out var url)
            || !release.Assets.TryGetValue(LinuxReleaseLogic.SumsName, out var sumsUrl)
            || !release.Assets.TryGetValue(LinuxReleaseLogic.SignatureName, out var sigUrl))
        {
            log(L.T("В выпуске нет нужных файлов: ") + asset);
            return null;
        }

        var sums = await GetLimitedAsync(sumsUrl, MaxSumsSize);
        var sig = Encoding.UTF8.GetString(await GetLimitedAsync(sigUrl, MaxSumsSize));
        if (!LinuxReleaseLogic.VerifySums(sums, sig))
        {
            log(L.T("Подпись выпуска не подтверждена — обновление отменено."));
            return null;
        }
        var expected = LinuxReleaseLogic.ExpectedHash(Encoding.UTF8.GetString(sums), asset);
        if (expected is null)
        {
            log(L.T("Файла нет в списке контрольных сумм выпуска: ") + asset);
            return null;
        }

        var dir = Path.Combine(AppPaths.Cache, "update");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, asset);
        var tmp = path + "." + Path.GetRandomFileName() + ".part";
        try
        {
            log(L.T("Скачиваю ") + asset + "…");
            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > MaxPackageSize) throw new InvalidDataException("too large");
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmp);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await src.ReadAsync(buffer)) > 0)
                {
                    total += read;
                    if (total > MaxPackageSize) throw new InvalidDataException("too large");
                    await dst.WriteAsync(buffer.AsMemory(0, read));
                }
            }

            string actual;
            await using (var f = File.OpenRead(tmp))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
            if (actual != expected)
            {
                log(L.T("Контрольная сумма не совпала — обновление отменено."));
                return null;
            }
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static async Task<byte[]> GetLimitedAsync(string url, long limit)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync();
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await s.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + read > limit) throw new InvalidDataException("too large");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    // Ставит проверенный файл. Пакеты — системным менеджером под одним запросом пароля,
    // архив — заменой исполняемого файла на месте (работающая копия при этом не ломается).
    public static async Task<bool> ApplyAsync(InstallKind kind, string file, Version version, Action<string> log)
    {
        // Без pkexec (серверные сборки, минимальные системы) окно пароля не показать —
        // подсказываем команду, которой пакет ставится вручную
        if (kind is InstallKind.Deb or InstallKind.Rpm && !Shell.Exists("pkexec"))
        {
            log(L.T("Нет pkexec — поставьте скачанный и проверенный пакет командой: ")
                + (kind == InstallKind.Deb ? "sudo apt install '" : "sudo dnf install '") + file + "'");
            return false;
        }
        switch (kind)
        {
            case InstallKind.Deb:
                return (Shell.Exists("apt-get")
                    ? await Shell.RunAsync("pkexec", new[] { "apt-get", "install", "-y", file }, log)
                    : await Shell.RunAsync("pkexec", new[] { "dpkg", "-i", file }, log)).Code == 0;

            case InstallKind.Rpm:
                // Подпись выпуска уже проверена выше, своего GPG-ключа у пакета нет
                if (Shell.Exists("dnf"))
                    return (await Shell.RunAsync("pkexec", new[] { "dnf", "install", "-y", "--nogpgcheck", file }, log)).Code == 0;
                if (Shell.Exists("zypper"))
                    return (await Shell.RunAsync("pkexec",
                        new[] { "zypper", "--non-interactive", "install", "--allow-unsigned-rpm", file }, log)).Code == 0;
                return (await Shell.RunAsync("pkexec", new[] { "rpm", "-U", file }, log)).Code == 0;

            case InstallKind.Portable:
                return await ReplaceExecutableAsync(file, version, log);

            default:
                return false;
        }
    }

    private static async Task<bool> ReplaceExecutableAsync(string archive, Version version, Action<string> log)
    {
        var exe = ExePath;
        if (exe is null) return false;
        var entryName = $"ven4tools-{version}/ven4tools";
        var tmp = exe + "." + Path.GetRandomFileName() + ".new";
        try
        {
            var found = false;
            await using (var fs = File.OpenRead(archive))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                using var tar = new TarReader(gz);
                while (await tar.GetNextEntryAsync() is { } entry)
                {
                    if (entry.Name.TrimStart('.', '/') != entryName || entry.EntryType != TarEntryType.RegularFile) continue;
                    if (entry.Length > MaxPackageSize || entry.DataStream is null) return false;
                    await using (var dst = File.Create(tmp))
                        await entry.DataStream.CopyToAsync(dst);
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                log(L.T("В архиве выпуска нет файла ") + entryName);
                return false;
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            // Переименование поверх запущенного файла в Linux допустимо: работающая копия
            // держит старый файл открытым до выхода
            File.Move(tmp, exe, overwrite: true);
            log(L.T("Новая версия записана: ") + exe);
            return true;
        }
        catch (Exception ex)
        {
            log(L.T("Не удалось заменить файл программы: ") + ex.Message);
            return false;
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static void Restart()
    {
        if (ExePath is { } exe)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false });
    }
}
