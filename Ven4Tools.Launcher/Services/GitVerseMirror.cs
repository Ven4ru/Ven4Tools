using System;
using System.Text.RegularExpressions;

namespace Ven4Tools.Launcher.Services;

/// <summary>Публичная ветка с теми же файлами, что и на CDN. Авторизация не нужна.</summary>
internal static class GitVerseMirror
{
    internal const string Root = "https://gitverse.ru/api/repos/Ven4ru/Ven4Tools/raw/branch/releases/";
    internal static string ManifestFor(string manifestUrl) =>
        Root + (ManifestEdition.ExpectedFor(manifestUrl) == ManifestEdition.Win10Legacy ? "legacy/" : "") + "version.json";
    private const string VersionPattern = @"[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}";

    internal static string? Artifact(string? version, string? hash, bool launcher, string? cdnUrl = null) =>
        Artifact(version, hash, launcher, cdnUrl?.StartsWith(
            "https://cdn.ven4tools.ru/releases/legacy/", StringComparison.Ordinal) == true);

    internal static string? Artifact(string? version, string? hash, bool launcher, bool legacy)
    {
        if (!DownloadValidator.IsValidSha256(hash) || version == null ||
            !Regex.IsMatch(version, @"\A" + VersionPattern + @"\z")) return null;
        string folder = legacy ? "legacy/" : "";
        if (legacy) version += "-win10legacy";
        return Root + folder + (launcher ? $"Ven4Tools.Setup-{version}.exe" : $"Ven4Tools-Client-{version}.zip");
    }

    internal static bool IsArtifact(string url) => IsArtifact(url, false) || IsArtifact(url, true);

    internal static bool IsArtifact(string url, bool legacy)
    {
        string prefix = Root + (legacy ? "legacy/" : "");
        string version = VersionPattern + (legacy ? "-win10legacy" : "");
        return url.StartsWith(prefix, StringComparison.Ordinal) &&
            Regex.IsMatch(url[prefix.Length..], @"\A(?:Ven4Tools-Client-" + version +
                @"\.zip|Ven4Tools\.Setup-" + version + @"\.exe)\z");
    }
}
