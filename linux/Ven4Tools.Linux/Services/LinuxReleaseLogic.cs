using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ven4Tools.Linux.Services;

// Способ установки Ven4Tools: от него зависит, какой файл выпуска качать и как ставить.
public enum InstallKind
{
    // Архив tar.gz распакован в папку пользователя: файл заменяется на месте
    Portable,
    // Пакет .deb (Ubuntu, Mint, Debian): ставится через apt-get с запросом пароля
    Deb,
    // Пакет .rpm (Fedora, в том числе из COPR): ставится через dnf с запросом пароля
    Rpm,
    // Поставлен иначе (AUR, папка без права записи): обновляет менеджер пакетов или сам пользователь
    Managed,
}

public sealed record LinuxRelease(Version Version, string Tag, string Notes, string PageUrl, IReadOnlyDictionary<string, string> Assets);

// Чистая логика автообновления без сети и интерфейса — её проверяют модульные тесты.
//
// Выпуски Linux лежат в общем репозитории рядом с выпусками клиента и лаунчера Windows,
// поэтому из списка берутся только теги linux-v*. Подлинность: файл SHA256SUMS выпуска
// подписан ECDSA-ключом обновлений (тем же, что подписывает version.json лаунчера),
// но со своим префиксом домена — подпись манифеста лаунчера за подпись выпуска Linux
// не примется. Хеш скачанного пакета сверяется с подписанным SHA256SUMS.
public static class LinuxReleaseLogic
{
    public const string TagPrefix = "linux-v";
    public const string SumsName = "SHA256SUMS";
    public const string SignatureName = "SHA256SUMS.sig";

    // Тот же префикс должен использовать Tools/LinuxReleaseSigner
    private const string DomainSeparator = "Ven4Tools.LinuxRelease.v1\n";

    // Публичная половина ключа обновлений (Tools/UpdateManifestSigner/update-manifest-signing-public.pem).
    // Приватная — только у автора проекта, вне репозитория.
    private const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEt0vWMRNJZnDnb2xPqRdBWerr7bql
        LSxdtvngwUE1R7MqX1BjRv6mv8Fg465l5RQHV5IUWu5a3F/QOaQlnXmS2g==
        -----END PUBLIC KEY-----
        """;

    // Самый новый выпуск Linux из ответа GitHub API (/releases), если он новее текущего.
    // Черновики и предварительные выпуски пропускаются.
    public static LinuxRelease? PickLatest(string releasesJson, Version current)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        LinuxRelease? best = null;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (Bool(r, "draft") || Bool(r, "prerelease")) continue;
            var tag = Str(r, "tag_name");
            if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)) continue;
            if (ParseVersion(tag[TagPrefix.Length..]) is not { } version) continue;
            if (best is not null && version <= best.Version) continue;

            var assets = new Dictionary<string, string>(StringComparer.Ordinal);
            if (r.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var a in list.EnumerateArray())
                    if (Str(a, "name") is { } name && Str(a, "browser_download_url") is { } url && IsGitHubUrl(url))
                        assets[name] = url;

            best = new LinuxRelease(version, tag, Str(r, "body") ?? "", Str(r, "html_url") ?? "", assets);
        }
        return best is not null && best.Version > Normalize(current) ? best : null;
    }

    // «7.3.0» → 7.3.0; хвосты вида «-beta» и четвёртое число не принимаются
    public static Version? ParseVersion(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 3) return null;
        var n = new int[3];
        for (var i = 0; i < 3; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n[i]))
                return null;
        return new Version(n[0], n[1], n[2]);
    }

    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    public static string AssetName(InstallKind kind, Version v) => kind switch
    {
        InstallKind.Deb => $"ven4tools_{v}_amd64.deb",
        InstallKind.Rpm => $"ven4tools-{v}-1.x86_64.rpm",
        _ => $"Ven4Tools-Linux-{v}.tar.gz",
    };

    public static bool VerifySums(byte[] sums, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(PublicKey);
            var data = Encoding.UTF8.GetBytes(DomainSeparator).Concat(sums).ToArray();
            return key.VerifyData(data, Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    // Хеш файла из SHA256SUMS (формат sha256sum: «<64 hex>  <имя>», допускается «*» перед именем)
    public static string? ExpectedHash(string sums, string fileName)
    {
        foreach (var raw in sums.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 66) continue;
            var hash = line[..64];
            var name = line[64..].TrimStart(' ').TrimStart('*');
            if (name == fileName && hash.All(Uri.IsHexDigit)) return hash.ToLowerInvariant();
        }
        return null;
    }

    // Файлы выпуска берутся только с GitHub: адрес из ответа API не уводит на чужой сервер
    public static bool IsGitHubUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttps
        && u.Host == "github.com"
        && u.AbsolutePath.StartsWith("/Ven4ru/Ven4Tools/releases/download/", StringComparison.Ordinal);

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
