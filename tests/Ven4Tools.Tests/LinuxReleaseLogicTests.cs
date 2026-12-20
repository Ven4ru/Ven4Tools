using System.Text;
using Ven4Tools.Linux.Services;
using Xunit;

namespace Ven4Tools.Tests;

// Автообновление Linux-версии: выбор выпуска из ответа GitHub, подпись SHA256SUMS, разбор сумм.
public class LinuxReleaseLogicTests
{
    // Подписано настоящим ключом обновлений через Tools/LinuxReleaseSigner; хеши выдуманные,
    // версия 0.0.1 — такой выпуск клиент никогда не примет как новый.
    private const string SampleSums =
        "1bbcad29320f20847a515cc854063cda0ddaea20cdcff45eb6b5e0e9ee15fbd4  Ven4Tools-Linux-0.0.1.tar.gz\n" +
        "042896dc1966b8a6214e5383aba5b8b931cfa049d17aafa37eb8a77c859b95da  ven4tools_0.0.1_amd64.deb\n" +
        "dba0082ec68e72d47fa926dcc91fb9b00961ceb4342554a0c2aa567144a5a6d3  ven4tools-0.0.1-1.x86_64.rpm\n";
    private const string SampleSignature =
        "oZYBEGB/LdDgobDVr1zWRqAdjXq4LkYhaBg3czcnX2nwgVuKGzIK2VSnOU7Io83gzPzw3byUCuuAeKCzS9Lj0w==";

    private static string Release(string tag, bool draft = false, bool pre = false, string? assetUrl = null) => $$"""
        {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},
         "body":"notes","html_url":"https://github.com/Ven4ru/Ven4Tools/releases/tag/{{tag}}",
         "assets":[{"name":"SHA256SUMS","browser_download_url":"{{assetUrl ?? $"https://github.com/Ven4ru/Ven4Tools/releases/download/{tag}/SHA256SUMS"}}"}]}
        """;

    private static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    [Fact]
    public void PickLatest_БерётТолькоВыпускиLinux()
    {
        var json = List(Release("v9.9.9"), Release("launcher-v9.0.0"), Release("linux-v7.3.0"), Release("linux-v7.1.0"));
        var r = LinuxReleaseLogic.PickLatest(json, new Version(7, 1, 0));
        Assert.NotNull(r);
        Assert.Equal(new Version(7, 3, 0), r!.Version);
        Assert.Equal("linux-v7.3.0", r.Tag);
        Assert.True(r.Assets.ContainsKey("SHA256SUMS"));
    }

    [Fact]
    public void PickLatest_ПропускаетЧерновикиИПредварительные()
    {
        var json = List(Release("linux-v8.0.0", draft: true), Release("linux-v7.9.0", pre: true), Release("linux-v7.3.0"));
        Assert.Equal(new Version(7, 3, 0), LinuxReleaseLogic.PickLatest(json, new Version(7, 1, 0))!.Version);
    }

    [Theory]
    [InlineData(7, 3, 0)]
    [InlineData(7, 4, 0)]
    public void PickLatest_НеНовееТекущей_Null(int a, int b, int c) =>
        Assert.Null(LinuxReleaseLogic.PickLatest(List(Release("linux-v7.3.0")), new Version(a, b, c)));

    [Fact]
    public void PickLatest_ЧетырёхчастнаяВерсияСборкиСравниваетсяПоТрём() =>
        Assert.Null(LinuxReleaseLogic.PickLatest(List(Release("linux-v7.3.0")), new Version(7, 3, 0, 0)));

    [Fact]
    public void PickLatest_ЧужойАдресФайлаОтбрасывается()
    {
        var json = List(Release("linux-v7.3.0", assetUrl: "https://evil.example/SHA256SUMS"));
        var r = LinuxReleaseLogic.PickLatest(json, new Version(7, 1, 0));
        Assert.NotNull(r);
        Assert.Empty(r!.Assets);
    }

    [Theory]
    [InlineData("7.3.0", true)]
    [InlineData("7.3", false)]
    [InlineData("7.3.0-beta", false)]
    [InlineData("7.3.0.1", false)]
    [InlineData("-1.0.0", false)]
    public void ParseVersion(string s, bool ok) => Assert.Equal(ok, LinuxReleaseLogic.ParseVersion(s) is not null);

    [Fact]
    public void VerifySums_ПодлиннаяПодпись() =>
        Assert.True(LinuxReleaseLogic.VerifySums(Encoding.UTF8.GetBytes(SampleSums), SampleSignature));

    [Fact]
    public void VerifySums_ИзменённыйСписокНеПроходит() =>
        Assert.False(LinuxReleaseLogic.VerifySums(Encoding.UTF8.GetBytes(SampleSums.Replace("1bbc", "0bbc")), SampleSignature));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("не base64")]
    public void VerifySums_НетПодписи(string? sig) =>
        Assert.False(LinuxReleaseLogic.VerifySums(Encoding.UTF8.GetBytes(SampleSums), sig));

    [Fact]
    public void ExpectedHash_НаходитФайлВыпуска()
    {
        Assert.Equal("042896dc1966b8a6214e5383aba5b8b931cfa049d17aafa37eb8a77c859b95da",
            LinuxReleaseLogic.ExpectedHash(SampleSums, LinuxReleaseLogic.AssetName(InstallKind.Deb, new Version(0, 0, 1))));
        Assert.NotNull(LinuxReleaseLogic.ExpectedHash(SampleSums, LinuxReleaseLogic.AssetName(InstallKind.Rpm, new Version(0, 0, 1))));
        Assert.NotNull(LinuxReleaseLogic.ExpectedHash(SampleSums, LinuxReleaseLogic.AssetName(InstallKind.Portable, new Version(0, 0, 1))));
    }

    [Fact]
    public void ExpectedHash_ДругаяВерсияНеНаходится() =>
        Assert.Null(LinuxReleaseLogic.ExpectedHash(SampleSums, LinuxReleaseLogic.AssetName(InstallKind.Deb, new Version(7, 3, 0))));

    [Fact]
    public void ExpectedHash_ЗвёздочкаИCrlf() =>
        Assert.Equal(new string('a', 64), LinuxReleaseLogic.ExpectedHash(new string('A', 64) + " *file.tar.gz\r\n", "file.tar.gz"));

    [Theory]
    [InlineData("https://github.com/Ven4ru/Ven4Tools/releases/download/linux-v7.3.0/x.deb", true)]
    [InlineData("http://github.com/Ven4ru/Ven4Tools/releases/download/linux-v7.3.0/x.deb", false)]
    [InlineData("https://github.com/Other/Ven4Tools/releases/download/linux-v7.3.0/x.deb", false)]
    [InlineData("https://github.com.evil.example/Ven4ru/Ven4Tools/releases/download/x.deb", false)]
    public void IsGitHubUrl(string url, bool ok) => Assert.Equal(ok, LinuxReleaseLogic.IsGitHubUrl(url));
}
