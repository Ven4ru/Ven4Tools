using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

public class PopularAndConsentTests
{
    [Fact]
    public void RankingRejectsUnknownDuplicateOrShortLists()
    {
        var allowed = Enumerable.Range(1,12).Select(n => $"app-{n}").ToArray();
        string json = System.Text.Json.JsonSerializer.Serialize(allowed);
        Assert.Equal(allowed, PopularApps.Parse(json, allowed));
        Assert.Null(PopularApps.Parse(json, allowed.Skip(1)));
        Assert.Null(PopularApps.Parse(json.Replace("app-12","app-11"), allowed));
        Assert.Null(PopularApps.Parse("[]", allowed));
    }

    [Fact]
    public void PopularOrderAndCategoryGroupingAreIndependent()
    {
        var vm = new Ven4Tools.ViewModels.CatalogViewModel();
        foreach (var id in new[] { "vlc", "7zip" })
            vm.Apps.Add(new Ven4Tools.ViewModels.AppRowViewModel(new AppInfo
                { Id = id, DisplayName = id, Category = AppCategory.Мультимедиа }));
        vm.CategoryFilter = PopularApps.Key;
        Assert.Empty(vm.AppsView.GroupDescriptions);
        Assert.Equal("7zip", vm.AppsView.Cast<Ven4Tools.ViewModels.AppRowViewModel>().First().AppId);
        vm.CategoryFilter = null;
        Assert.Single(vm.AppsView.GroupDescriptions);
    }

    [Fact]
    public void PopularIsFirstAfterAllAndPreservesOriginalCategory()
    {
        var vm = new Ven4Tools.ViewModels.CatalogViewModel();
        foreach (var id in new[] { "vlc", "custom-player" })
            vm.Apps.Add(new Ven4Tools.ViewModels.AppRowViewModel(new AppInfo
                { Id = id, DisplayName = id, Category = AppCategory.Мультимедиа }));
        Assert.Null(vm.CategoryChips[0].Key);
        Assert.Equal(PopularApps.Key, vm.CategoryChips[1].Key);
        Assert.Equal(1, vm.CategoryChips[1].Count);
        vm.ActiveCategoryChip = vm.CategoryChips[1];
        Assert.Single(vm.AppsView.Cast<object>());
        vm.ActiveCategoryChip = vm.CategoryChips[2];
        Assert.Equal(2, vm.AppsView.Cast<object>().Count());
    }

    [Fact]
    public void PopularDoesNotMoveAppsOrIncludeCustomEntries()
    {
        Assert.True(PopularApps.Matches(null, "Office", "vlc", false));
        Assert.True(PopularApps.Matches("Office", "Office", "vlc", false));
        Assert.True(PopularApps.Matches(PopularApps.Key, "Office", "VLC", false));
        Assert.False(PopularApps.Matches(PopularApps.Key, "Office", "vlc", true));
        Assert.False(PopularApps.Matches(PopularApps.Key, "Office", "other", false));
        Assert.False(PopularApps.Matches("Games", "Office", "vlc", false));
    }

    [Fact]
    public void OnlyOneCombinationPermitsPreview()
    {
        int count = 0;
        foreach (var outcome in System.Enum.GetValues<InstallOutcome>())
        for (int mask = 0; mask < 32; ++mask)
        {
            var id = InstallStatistics.Candidate((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0,
                (mask & 8) != 0, (mask & 16) != 0, outcome, "vlc");
            if (id == null) continue;
            Assert.Equal(1, mask);
            Assert.Equal(InstallOutcome.ConfirmedSuccess, outcome);
            Assert.Equal("vlc", id);
            count++;
        }
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("C:/private")]
    [InlineData("a@b.ru")]
    [InlineData("a b")]
    public void RejectsNonCatalogText(string value) =>
        Assert.Null(InstallStatistics.Candidate(true, false, false, false, false, InstallOutcome.ConfirmedSuccess, value));

    [Fact]
    public void ReportsOnlyKnownCodesWithVersionedConsent()
    {
        Assert.Equal("{\"consent\":\"2026-12-16.1\",\"app\":\"vlc\"}", InstallStatistics.Payload("vlc"));
        Assert.Null(InstallStatistics.Payload("private-local-package"));
    }
}
