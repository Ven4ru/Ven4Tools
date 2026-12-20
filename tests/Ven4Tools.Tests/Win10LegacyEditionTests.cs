using System;
using System.Buffers.Binary;
using System.IO;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Tests;

/// <summary>
/// Сборка лаунчера «для Windows 10 без обновлений»: граница сборок Windows, разбор флага
/// CET_COMPAT, коды wusa.exe и раздельный учёт номеров двух манифестов. В обычной сборке
/// (где идут проверки) редакция выключена — проверяется, что адреса прежние.
/// </summary>
public sealed class Win10LegacyEditionTests
{
    [Theory]
    [InlineData(19045, 2965, true)]
    [InlineData(19045, 6455, true)]
    [InlineData(19045, 6456, false)]
    [InlineData(19041, 1, true)]
    [InlineData(19040, 1, false)]
    [InlineData(19046, 1, false)]
    [InlineData(22631, 1, false)]
    [InlineData(26100, 1, false)]
    public void NeedsWorkaround_OnlyOldWindows10(int build, int ubr, bool expected)
    {
        Assert.Equal(expected, WindowsCetSupport.NeedsWorkaround(build, ubr));
    }

    [Fact]
    public void RegularBuild_UsesRegularManifestEverywhere()
    {
        Assert.False(LauncherEdition.IsWin10Legacy);
        Assert.True(LauncherEdition.UsesGitHubReleases);
        Assert.Equal(LauncherEdition.RegularManifestUrl, LauncherEdition.LauncherManifestUrl);
        Assert.Equal(LauncherEdition.RegularManifestUrl, LauncherEdition.ClientManifestUrl);
        Assert.Equal("https://cdn.ven4tools.ru/version.json", LauncherEdition.RegularManifestUrl);
    }

    [Fact]
    public void ManifestSequence_SeparateFileForLegacyManifest()
    {
        Assert.Equal(ManifestSequenceGuard.FileName,
            LauncherEdition.ManifestSequenceFileNameFor(LauncherEdition.RegularManifestUrl));
        Assert.NotEqual(ManifestSequenceGuard.FileName,
            LauncherEdition.ManifestSequenceFileNameFor(LauncherEdition.LegacyManifestUrl));
        Assert.Same(ManifestSequenceGuard.Default, ManifestSequenceGuard.ForManifest(LauncherEdition.RegularManifestUrl));
        Assert.NotSame(ManifestSequenceGuard.Default, ManifestSequenceGuard.ForManifest(LauncherEdition.LegacyManifestUrl));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3010, true)]
    [InlineData(0x00240006, true)]
    [InlineData(unchecked((int)0x80240017), false)]
    [InlineData(unchecked((int)0x80070422), false)]
    [InlineData(5, false)]
    public void WusaExitCode_InstalledOnlyOnSuccessCodes(int code, bool installed)
    {
        var result = WindowsCetUpdate.Describe(code);
        Assert.Equal(installed, result.Outcome == WindowsCetUpdate.Outcome.Installed);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public void WusaExitCode_UacRefusalIsCancelled()
    {
        Assert.Equal(WindowsCetUpdate.Outcome.Cancelled, WindowsCetUpdate.Describe(1223).Outcome);
    }

    [Fact]
    public void RebootDetection_BootAfterMarkerOnly()
    {
        var marked = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
        // Запись автозапуска сработала через 5 минут без перезагрузки: система работает 3 часа.
        Assert.False(WindowsCetUpdate.RebootedAfter(marked, marked.AddMinutes(5), TimeSpan.FromHours(3)));
        // Перезагрузка через 10 минут после отметки, система работает 2 минуты.
        Assert.True(WindowsCetUpdate.RebootedAfter(marked, marked.AddMinutes(12), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void UpdatePackage_OnlyFromMicrosoftCatalogOverHttps()
    {
        var uri = new Uri(WindowsCetUpdate.DownloadUrl);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
        Assert.EndsWith(".download.windowsupdate.com", uri.Host, StringComparison.OrdinalIgnoreCase);
        Assert.Matches("^[0-9a-f]{64}$", WindowsCetUpdate.Sha256);
    }

    [Theory]
    [InlineData(1u, true)]
    [InlineData(0u, false)]
    [InlineData(0x40u, false)]
    [InlineData(0x41u, true)]
    public void CetFlag_ReadFromDebugDirectory(uint flags, bool expected)
    {
        Assert.Equal(expected, PeCetCompat.IsCetCompat(BuildPe(flags, withExEntry: true)));
        using var ms = new MemoryStream(BuildPe(flags, withExEntry: true));
        Assert.Equal(expected, PeCetCompat.IsCetCompat(ms));
    }

    [Fact]
    public void CetFlag_AbsentEntryOrGarbage_IsFalse()
    {
        Assert.False(PeCetCompat.IsCetCompat(BuildPe(1, withExEntry: false)));
        Assert.False(PeCetCompat.IsCetCompat(new byte[] { (byte)'M', (byte)'Z', 1, 2, 3 }));
        Assert.False(PeCetCompat.IsCetCompat(new byte[4096]));
        Assert.False(PeCetCompat.IsCetCompatFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe")));
    }

    // Минимальный образ PE32+: одна секция, отладочный каталог из одной записи.
    private static byte[] BuildPe(uint flags, bool withExEntry)
    {
        var d = new byte[0x400];
        d[0] = (byte)'M'; d[1] = (byte)'Z';
        const int pe = 0x40;
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(0x3C), pe);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(pe), 0x00004550);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(pe + 4), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(pe + 6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(pe + 20), 0xF0);
        int opt = pe + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(opt), 0x20B);
        int debugDir = opt + 112 + 6 * 8;
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(debugDir), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(debugDir + 4), 28);
        int section = opt + 0xF0;
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(section + 8), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(section + 12), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(section + 16), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(section + 20), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x200 + 12), withExEntry ? 20u : 2u);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(0x200 + 24), 0x300);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x300), flags);
        return d;
    }

    // Английский пакет редакции — по своим адресам releases/legacy/lang/, не по адресам обычного
    // лаунчера той же версии (там другой пакет, его хеш не совпал бы с вшитым) и не с GitHub.
    [Fact]
    public void LegacyEnglishPack_HasOwnAddresses()
    {
        var urls = LauncherLanguage.LegacyEnglishUrls("3.15.0");
        Assert.All(urls, u => Assert.Contains("/releases/legacy/lang/launcher-3.15.0-en.json", u));
        Assert.DoesNotContain(urls, u => u.Contains("github.com"));
    }

    // Адрес манифеста редакции ждёт свою редакцию, обычный — обычную.
    [Fact]
    public void ManifestEdition_FollowsManifestAddress()
    {
        Assert.Equal(ManifestEdition.Win10Legacy, ManifestEdition.ExpectedFor(LauncherEdition.LegacyManifestUrl));
        Assert.Equal(ManifestEdition.Regular, ManifestEdition.ExpectedFor(LauncherEdition.RegularManifestUrl));
    }
}
