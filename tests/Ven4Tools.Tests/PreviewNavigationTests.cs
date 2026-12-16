extern alias client;
using Ven4Tools.Views;
using Ven4Tools.Services;
using Ven4Tools.Models;
using Ven4Tools.ViewModels;
using Channel = client::Ven4Tools.Shared.ClientControlChannel;

namespace Ven4Tools.Tests;

public class PreviewNavigationTests
{
    [Fact]
    public void KitDetectsMissingClientDamagedJsonAndChangedScript()
    {
        var root = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory(OfflineKitBuilder.ClientFolderName);
            var exe = System.IO.Path.Combine(dir.FullName, "Ven4Tools.exe");
            var script = System.IO.Path.Combine(root.FullName, ReinstallKitBuilder.LauncherFileName);
            var json = System.IO.Path.Combine(root.FullName, ReinstallKitBuilder.AnswerFileName);
            System.IO.File.WriteAllText(script, ReinstallKitBuilder.LauncherScript);
            System.IO.File.WriteAllText(json, ReinstallKitBuilder.BuildAnswerFile([], false, false));
            Assert.Single(ReinstallKitBuilder.CheckFiles(root.FullName));
            System.IO.File.WriteAllText(exe, "fixture");
            Assert.Empty(ReinstallKitBuilder.CheckFiles(root.FullName));
            System.IO.File.WriteAllText(json, "{");
            System.IO.File.AppendAllText(script, "changed");
            Assert.Equal(2, ReinstallKitBuilder.CheckFiles(root.FullName).Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void NoticesKeepLatestThirtyAndMergeImmediateDuplicates()
    {
        var file = System.IO.Path.GetTempFileName();
        try
        {
            var history = new NoticeHistory(file);
            for (int i = 0; i <= 30; i++) history.Add("test", i.ToString());
            history.Add("test", "30");
            var items = history.Read();
            Assert.Equal(30, items.Length);
            Assert.Equal("30", items.First().Body);
            Assert.Equal("1", items.Last().Body);
        }
        finally { System.IO.File.Delete(file); }
    }

    [Theory]
    [InlineData("\uFEFFмало места", "disk")]
    [InlineData("еженедельный", "review")]
    [InlineData("МАЛО места", "disk")]
    [InlineData("тормозит", "diagnostics")]
    [InlineData("реклама", "debloater")]
    [InlineData("переустановке", "kit")]
    public void SearchLocatesTask(string phrase, string page) =>
        Assert.Contains(TaskLink.Find(phrase), result => result.Page == page);

    [Fact]
    public void WeeklyReviewRollsOverWithoutRunningTwice()
    {
        var monday = new DateTime(2026, 12, 14, 10, 0, 0);
        var twice = new WeeklyReview().Configure(true, 0, 10, monday, 5, 15);
        Assert.Equal(monday.AddMinutes(15), twice.Due);
        Assert.Equal(monday.AddDays(2).AddMinutes(15), twice.Next(monday.AddMinutes(15)));
        var plan = new WeeklyReview().Configure(true, 0, 10, monday.AddMinutes(-1));
        Assert.Equal(monday, plan.Due);
        Assert.Equal(monday.AddDays(7), plan.Next(monday));
        Assert.Equal(monday.AddDays(7), plan.Next(monday.AddDays(6)));
        Assert.Null(plan.Configure(false, 0, 10, monday).Due);
        Assert.Equal(monday.AddDays(6).AddHours(13), plan.Configure(true, 6, 23, monday).Due);
    }

    [Theory]
    [InlineData("shutdown")]
    [InlineData("--install")]
    [InlineData("catalog\nshutdown")]
    [InlineData("set:games")]
    [InlineData("")]
    public void RemoteNavigationRejectsCommands(string page) => Assert.False(Channel.IsPage(page));

    [Theory]
    [InlineData("catalog")]
    [InlineData("disk")]
    [InlineData("diagnostics")]
    [InlineData("updates")]
    public void RemotePageOpensWithoutInstallRequest(string page)
    {
        Assert.True(Channel.IsPage(page));
        var parsed = UnattendedCommandLine.Parse(new[] { "--page", page }, File.ReadAllText, out var request, out _);
        Assert.Equal(UnattendedCommandLine.ParseStatus.None, parsed);
        Assert.Null(request);
    }

    [Fact]
    public void SpeedExcludesPreviousDownloadsAndResetsAfterRestart()
    {
        var meter = new Ven4Tools.Launcher.Services.TransferMeter();
        Assert.Null(meter.Measure(4000, 10000, 0)!.Speed);
        Assert.Null(meter.Measure(4100, 10000, 50));
        var sample = meter.Measure(5000, 10000, 1000)!;
        Assert.Equal(1000d, sample.Speed);
        Assert.Equal(5, sample.Seconds);
        Assert.Equal(50, sample.Percent);
        Assert.Null(meter.Measure(100, null, 1100)!.Speed);
        Assert.Null(meter.Measure(200, null, 2000)!.Seconds);
    }

    [Fact]
    public void DiskPreviewDoesNotTreatUnknownSizesAsZero()
    {
        var row = new CleanupCategoryRow(DiskCleanupService.Categories[0]);
        Assert.Empty(DiskSpaceViewModel.Estimate([row], 100));
        row.IsSelected = true;
        Assert.Contains("неизвестен", DiskSpaceViewModel.Estimate([row], 100));
        row.Bytes = 1024 * 1024;
        Assert.Contains(DiskCleanupService.FormatSize(3 * 1024 * 1024),
            DiskSpaceViewModel.Estimate([row], 2 * 1024 * 1024));
    }

    [Fact]
    public void SessionsKeepOldRecordsAndSeparateBatches()
    {
        var groups = HistoryViewModel.GroupSessions([
            new HistoryEntry(), new HistoryEntry { SessionId = "a", Success = true },
            new HistoryEntry { SessionId = "a" }, new HistoryEntry { SessionId = "b" }]);
        Assert.Equal(new[] { "", "a", "b" }, groups.Select(x => x.Id));
        Assert.Contains("✓ 1", groups[1].Label);
        Assert.Contains("× 1", groups[1].Label);
    }
}
