using System.Net.Http;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Tests;

public sealed class BuildCandidatesTests
{
    [Fact]
    public void UpdateConsentRequiresSameBuildAndFreshHash()
    {
        var now = DateTime.UtcNow;
        var hash = new string('a', 64);
        var plan = new UpdateContinuation("4", "8", hash, now);
        Assert.True(plan.Matches("4", "8", hash.ToUpperInvariant(), now));
        Assert.False(plan.Matches("3", "8", hash, now));
        Assert.False(plan.Matches("4", "9", hash, now));
        Assert.False(plan.Matches("4", "8", new string('b', 64), now));
        Assert.False(plan.Matches("4", "8", hash, now.AddHours(2)));
        Assert.False(plan.Matches("4", "8", hash, now.AddSeconds(-1)));
    }

    [Fact]
    public void UpdateConsentIsSingleUse()
    {
        var file = System.IO.Path.GetTempFileName();
        try
        {
            var plan = new UpdateContinuation("4", "8", new string('a', 64), DateTime.UtcNow);
            plan.Write(file);
            Assert.Equal(plan, UpdateContinuation.Consume(file));
            Assert.Null(UpdateContinuation.Consume(file));
            System.IO.File.WriteAllText(file, "{");
            Assert.Null(UpdateContinuation.Consume(file));
        }
        finally { System.IO.File.Delete(file); }
    }

    private const string CdnUrl = "https://cdn.ven4tools.ru/releases/x.zip";
    private const string HostingUrl = "https://ven4tools.ru/releases/x.zip";
    private const string GithubUrl = "https://github.com/Ven4ru/Ven4Tools/releases/download/x.zip";

    private static readonly HttpClient Normal = new();
    private static readonly HttpClient Pinned = new();

    [Theory]
    [InlineData(true, "Ven4Tools.Setup-3.15.1-win10legacy.exe")]
    [InlineData(false, "Ven4Tools-Client-3.15.1-win10legacy.zip")]
    public void GitVerseSeparatesEditions(bool launcher, string filename)
    {
        var hash = new string('b', 64);
        var legacy = GitVerseMirror.Artifact("3.15.1", hash, launcher, true)!;
        Assert.Equal(GitVerseMirror.Root + "legacy/" + filename, legacy);
        Assert.Equal(legacy, GitVerseMirror.Artifact("3.15.1", hash, launcher, "https://cdn.ven4tools.ru/releases/legacy/" + filename));
        Assert.Equal(GitVerseMirror.Root + "legacy/version.json", GitVerseMirror.ManifestFor("https://cdn.ven4tools.ru/legacy/version.json"));
        Assert.True(GitVerseMirror.IsArtifact(legacy));
        Assert.True(GitVerseMirror.IsArtifact(legacy, true));
        Assert.False(GitVerseMirror.IsArtifact(legacy, false));
        Assert.False(GitVerseMirror.IsArtifact(legacy.Replace("-win10legacy", ""), true));
        Assert.False(GitVerseMirror.IsArtifact(GitVerseMirror.Artifact("3.15.1", hash, launcher, false)!, true));
    }

    [Theory]
    [InlineData(true, "Ven4Tools.Setup-3.15.1.exe")]
    [InlineData(false, "Ven4Tools-Client-3.15.1.zip")]
    public void GitVersePreferenceKeepsAllFallbacks(bool launcher, string file)
    {
        string? link = GitVerseMirror.Artifact("3.15.1", new string('a', 64), launcher);
        Assert.Equal(GitVerseMirror.Root + file, link);
        Assert.True(GitVerseMirror.IsArtifact(link!));
        var sources = FallbackDownloader.BuildCandidates(DownloadSource.GitVerse,
            CdnUrl, HostingUrl, GithubUrl, Normal, Pinned, link);
        Assert.Equal("GitVerse", sources[0].SourceLabel);
        Assert.Equal(link, sources[0].Url);
        Assert.Equal(Build(DownloadSource.Auto), sources.Skip(1));
        Assert.False(GitVerseMirror.IsArtifact(link + "?file=other"));
        Assert.False(GitVerseMirror.IsArtifact(link!.Replace("Ven4ru", "other")));
        Assert.False(GitVerseMirror.IsArtifact(link!.Replace("https:", "http:")));
    }

    [Fact]
    public void MirrorRequiresExactReleaseAndManifestHash()
    {
        Assert.Null(GitVerseMirror.Artifact("7.3.0", null, false));
        Assert.Null(GitVerseMirror.Artifact("../7.3.0", new string('A', 64), false));
        Assert.Null(GitVerseMirror.Artifact("7.3.0", "abc", true));
        Assert.Equal(5, (int)DownloadSource.GitVerse);
        Assert.Equal(4, (int)DownloadSource.HostingMirror);
    }

    private static List<DownloadCandidate> Build(DownloadSource preference) =>
        FallbackDownloader.BuildCandidates(preference, CdnUrl, HostingUrl, GithubUrl, Normal, Pinned);

    [Fact]
    public void Auto_UsesCdnDomainCdnIpHostingGithubOrder()
    {
        var result = Build(DownloadSource.Auto);

        Assert.Equal(4, result.Count);
        Assert.Equal("CDN", result[0].SourceLabel);
        Assert.Same(Normal, result[0].Client);
        Assert.Equal(CdnUrl, result[0].Url);

        Assert.Equal("CDN (прямой IP)", result[1].SourceLabel);
        Assert.Same(Pinned, result[1].Client);
        Assert.Equal(CdnUrl, result[1].Url); // та же ссылка, другой транспорт

        Assert.Equal("Хостинг", result[2].SourceLabel);
        Assert.Equal(HostingUrl, result[2].Url);

        Assert.Equal("GitHub", result[3].SourceLabel);
        Assert.Equal(GithubUrl, result[3].Url);
    }

    [Fact]
    public void Github_MovesGithubToFrontKeepingRestOrder()
    {
        var result = Build(DownloadSource.Github);

        Assert.Equal(new[] { "GitHub", "CDN", "CDN (прямой IP)", "Хостинг" },
            result.Select(c => c.SourceLabel).ToArray());
    }

    [Fact]
    public void HostingMirror_MovesHostingToFront()
    {
        var result = Build(DownloadSource.HostingMirror);

        Assert.Equal(new[] { "Хостинг", "CDN", "CDN (прямой IP)", "GitHub" },
            result.Select(c => c.SourceLabel).ToArray());
    }

    [Fact]
    public void CdnDirectIp_MovesDirectIpToFront()
    {
        var result = Build(DownloadSource.CdnDirectIp);

        Assert.Equal(new[] { "CDN (прямой IP)", "CDN", "Хостинг", "GitHub" },
            result.Select(c => c.SourceLabel).ToArray());
        Assert.Same(Pinned, result[0].Client);
    }

    [Fact]
    public void CdnDomain_KeepsCdnDomainFirst()
    {
        var result = Build(DownloadSource.CdnDomain);

        Assert.Equal(new[] { "CDN", "CDN (прямой IP)", "Хостинг", "GitHub" },
            result.Select(c => c.SourceLabel).ToArray());
    }

    [Fact]
    public void SkipsNullAndEmptyUrls()
    {
        // CDN недоступен (нет CDN/зеркала) — остаётся только GitHub.
        var result = FallbackDownloader.BuildCandidates(
            DownloadSource.Auto, cdnUrl: null, cdnMirrorHostingUrl: "  ", githubUrl: GithubUrl, Normal, Pinned);

        Assert.Single(result);
        Assert.Equal("GitHub", result[0].SourceLabel);
    }

    [Fact]
    public void EmptyWhenNoUrlsProvided()
    {
        var result = FallbackDownloader.BuildCandidates(
            DownloadSource.Auto, cdnUrl: null, cdnMirrorHostingUrl: null, githubUrl: null, Normal, Pinned);

        Assert.Empty(result);
    }

    [Fact]
    public void DoesNotDuplicateIdenticalUrlAndClientPair()
    {
        // Зеркало указывает на тот же URL с тем же (обычным) клиентом, что CDN-домен —
        // дубль (Url, Client) не добавляется. CDN(прямой IP) — тот же URL, но другой
        // клиент, поэтому остаётся отдельным кандидатом.
        var result = FallbackDownloader.BuildCandidates(
            DownloadSource.Auto, CdnUrl, cdnMirrorHostingUrl: CdnUrl, githubUrl: null, Normal, Pinned);

        Assert.Equal(2, result.Count);
        Assert.Equal("CDN", result[0].SourceLabel);
        Assert.Equal("CDN (прямой IP)", result[1].SourceLabel);
    }
}
