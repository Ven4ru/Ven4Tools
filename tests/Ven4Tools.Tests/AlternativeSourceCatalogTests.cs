using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

public sealed class AlternativeSourceCatalogTests
{
    [Fact]
    public void СвояСсылка_НеЗаменяетСсылкуКаталога_КНейОтноситсяSha256()
    {
        using var dir = new TemporaryDirectory();
        var store = new AlternativeSourceStore(Path.Combine(dir.Path, "alternatives.json"));
        store.Set("example", "Other.App", null, false);
        store.Set("example", null, "https://example.com/mirror.exe", false);
        var catalog = new MasterCatalog
        {
            Apps = new() { new Models.App { Id = "example", WingetId = "Vendor.App", DownloadUrl = "https://vendor.example/a.exe" } }
        };

        store.ApplyToCatalog(catalog);

        Assert.Equal("Other.App", catalog.Apps[0].WingetId);
        Assert.Equal("https://vendor.example/a.exe", catalog.Apps[0].DownloadUrl);
    }
}
