using System.Collections.Generic;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Tests;

public sealed class ClientReleaseAssetsTests
{
    [Fact]
    public void RegularClientIsSelectedEvenWhenLegacyComesFirst()
    {
        var legacy = new GitHubAsset { name = "Ven4Tools-Client-8.0.1-win10legacy.zip" };
        var regular = new GitHubAsset { name = "Ven4Tools-Client-8.0.1.zip" };
        var release = new GitHubRelease
        {
            tag_name = "v8.0.1",
            assets = new List<GitHubAsset> { legacy, regular }
        };
        Assert.Same(regular, ClientVersionMapper.FindClientZipAsset(release));
        Assert.False(ClientVersionMapper.IsClientZipAsset(legacy));
    }

    [Fact]
    public void LegacyAloneIsNotARegularClientRelease()
    {
        var onlyLegacy = new GitHubRelease
        {
            tag_name = "v8.0.1",
            assets = new List<GitHubAsset> { new() { name = "Ven4Tools-Client-8.0.1-WIN10LEGACY.ZIP" } }
        };
        Assert.Null(ClientVersionMapper.FindFirstStableClientRelease(new List<GitHubRelease> { onlyLegacy }));
    }
}
