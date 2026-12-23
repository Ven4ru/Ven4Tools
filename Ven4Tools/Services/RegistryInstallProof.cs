using Microsoft.Win32;
using System;

namespace Ven4Tools.Services;

// Только стандартные записи удаления. Никаких запросов WMI Win32_Product,
// запуска команд из реестра или передачи путей и версий на сервер.
internal static class RegistryInstallProof
{
    private const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // Не подменяем найденный winget результат и не считаем смену источника
    // подтверждением обновления. Проверяем только стандартные пакеты каталога.
    internal static (string Key, string Name, string Publisher)? Identity(string id) => id switch
    {
        "Yandex.Browser" => ("YandexBrowser", "Yandex", "Yandex"),
        "7zip.7zip" => ("7-Zip", "7-Zip", "Igor Pavlov"),
        "Notepad++.Notepad++" => ("Notepad++", "Notepad++", "Notepad++ Team"),
        "SumatraPDF.SumatraPDF" => ("SumatraPDF", "SumatraPDF", "Krzysztof Kowalczyk"),
        "voidtools.Everything" => ("Everything", "Everything", "voidtools"),
        "VideoLAN.VLC" => ("VLC media player", "VLC media player", "VideoLAN"),
        "Greenshot.Greenshot" => ("Greenshot_is1", "Greenshot", "Greenshot"),
        "Audacity.Audacity" => ("Audacity_is1", "Audacity", "Audacity Team"),
        "HandBrake.HandBrake" => ("HandBrake", "HandBrake", ""),
        "RARLab.WinRAR" => ("WinRAR archiver", "WinRAR", "win.rar GmbH"),
        "Git.Git" => ("Git_is1", "Git", "The Git Development Community"),
        "OpenJS.NodeJS" => ("", "Node.js", "Node.js Foundation"),
        "KeePassXCTeam.KeePassXC" => ("", "KeePassXC", "KeePassXC Team"),
        _ => null
    };

    internal static bool Matches(string id, string key, string name, string publisher, string version)
    {
        if (Identity(id) is not { } expected || !Version.TryParse(version, out _)) return false;
        if (expected.Key.Length == 0 ? !Guid.TryParseExact(key, "B", out _) : !key.Equals(expected.Key, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!publisher.Equals(expected.Publisher, StringComparison.OrdinalIgnoreCase)) return false;
        if (id == "RARLab.WinRAR" && Version.TryParse(version, out var v))
        {
            string label = "WinRAR " + v.Major + "." + v.Minor.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
            if (name == label + " (64-разрядная)" || name == label + " (64-bit)") return true;
        }
        return name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase)
            || name.Equals(expected.Name + " " + version, StringComparison.OrdinalIgnoreCase)
            || name.Equals(expected.Name + " " + version + " (x64)", StringComparison.OrdinalIgnoreCase)
            || name.Equals(expected.Name + " " + version + " (64-bit)", StringComparison.OrdinalIgnoreCase)
            || (id == "Notepad++.Notepad++" && name == "Notepad++ (64-bit x64)");
    }

    internal static bool MatchesBrowser(string version, string? product, string? fileVersion, bool trusted) =>
        trusted && product == "Yandex" && Version.TryParse(version, out _) && fileVersion == version;

    // Установщик браузера может вернуть ошибку после успешной установки основного модуля.
    // Проверяем только известный путь. Команды и пути из реестра не используем.
    internal static bool VerifiedBrowser(string version)
    {
        try
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!System.IO.Path.IsPathFullyQualified(root)) return false;
            var path = System.IO.Path.Combine(root, "Yandex", "YandexBrowser", "Application", "browser.exe");
            if (!System.IO.File.Exists(path)) return false;
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return MatchesBrowser(version, info.ProductName, info.ProductVersion,
                Ven4Tools.Shared.AuthenticodeVerifier.IsSignedByOrganization(path, new[] { "YANDEX LLC" }, out _));
        }
        catch (Exception) { return false; }
    }

    // null — нет достоверной проверки, пустая строка — подтверждено отсутствие.
    internal static string? Read(string id)
    {
        if (Identity(id) is not { } identity) return null;
        try
        {
            string result = "";
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(Root);
                if (root == null) continue;
                var keys = identity.Key.Length > 0 ? new[] { identity.Key } : root.GetSubKeyNames();
                foreach (var key in keys)
                {
                    if (identity.Key.Length == 0 && !Guid.TryParseExact(key, "B", out _)) continue;
                    using var entry = root.OpenSubKey(key);
                    if (entry == null) continue;
                    var name = entry.GetValue("DisplayName") as string ?? "";
                    if (identity.Key.Length == 0 && !name.Equals(identity.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    var publisher = entry.GetValue("Publisher") as string ?? "";
                    var version = entry.GetValue("DisplayVersion") as string ?? "";
                    if (!Matches(id, key, name, publisher, version) ||
                        string.IsNullOrWhiteSpace(entry.GetValue("UninstallString") as string)) return null;
                    if (result.Length > 0 && result != version) return null;
                    result = version;
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        { return null; }
    }
}
