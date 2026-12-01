using Ven4Tools.Models;
using Ven4Tools.Services;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>Выбранная версия: не теряется при перестройке строк и не записывается как поставленная зря.</summary>
public sealed class CatalogVersionChoiceTests
{
    private static AppRowViewModel Row() =>
        new(new AppInfo { Id = "example", DisplayName = "Example", AlternativeId = "Vendor.Example" });

    [Fact]
    public void СписокВерсий_СохраняетВыбранную()
    {
        var row = Row();
        row.RestoreVersion("1.0");

        Assert.True(row.SetVersions(new[] { "2.0", "1.0" }));
        Assert.Equal("1.0", row.PinnedVersion);
        Assert.Equal("2.0", row.LatestVersion);
    }

    [Fact]
    public void ВыбраннойВерсииБольшеНет_СтрокаСообщаетИВозвращаетсяКПоследней()
    {
        var row = Row();
        row.RestoreVersion("1.0");

        Assert.False(row.SetVersions(new[] { "2.0" }));
        Assert.Null(row.PinnedVersion);
    }

    [Fact]
    public void ВозвращённаяВерсия_НеСчитаетсяСамойНовой()
    {
        var row = Row();

        row.RestoreVersion("1.0");

        Assert.Equal("1.0", row.PinnedVersion);
        Assert.True(row.IsVersionComboEnabled);
        Assert.Null(row.LatestVersion);
    }

    [Fact]
    public void СменаПакета_СбрасываетВерсииПрежнего()
    {
        var row = Row();
        row.SetVersions(new[] { "2.0", "1.0" });
        row.SelectedVersionOption = "1.0";

        row.ResetVersions();

        Assert.Null(row.PinnedVersion);
        Assert.Null(row.LatestVersion);
        Assert.Equal(new[] { "Последняя" }, row.VersionOptions);
    }

    [Theory]
    [InlineData("1.0", InstallOutcome.ConfirmedSuccess, true)]
    [InlineData("1.0", InstallOutcome.AlreadyUpToDate, false)]
    [InlineData("1.0", InstallOutcome.Unconfirmed, false)]
    [InlineData("1.0", InstallOutcome.NotYetDetermined, false)]
    [InlineData(null, InstallOutcome.ConfirmedSuccess, false)]
    public void ПоставленнаяВерсия_ПишетсяТолькоПриПодтверждении(string? version, InstallOutcome outcome, bool expected) =>
        Assert.Equal(expected, CatalogViewModel.ShouldTrackVersion(version, outcome));

    [Fact]
    public void ТребуемоеМесто_БезИзвестногоРазмераБерётЗаглушку()
    {
        var known = Row();
        known.AvailableSizeMB = 40;

        Assert.Equal(40 + InstallSizeDefaults.UnknownSizeMB, CatalogViewModel.RequiredMegabytes(new[] { known, Row() }));
        Assert.Equal(0, CatalogViewModel.RequiredMegabytes(Array.Empty<AppRowViewModel>()));
    }

    [Fact]
    public void Карточка_НазываетУстановленнуюИКаталожнуюВерсии()
    {
        var row = Row();
        row.CatalogVersion = "2.0";
        row.CatalogSizeText = "~210 MB";
        var card = new AppCardViewModel(row, _ => Task.FromResult(true), "C:");

        Assert.Equal("2.0", card.VersionText);
        Assert.Equal("≈ 210 МБ", card.SizeText);

        row.IsInstalled = true;
        Assert.Equal("в каталоге 2.0", card.VersionText);

        row.InstalledVersion = "1.0";
        Assert.Equal("установлена 1.0, в каталоге 2.0", card.VersionText);

        row.InstalledVersion = "2.0";
        Assert.Equal("установлена 2.0", card.VersionText);
    }

    [Fact]
    public void Карточка_БезИдущейУстановки_ОтменятьНечего()
    {
        var card = new AppCardViewModel(Row(), _ => Task.FromResult(true), "C:");

        Assert.False(card.CanCancel);
        Assert.False(card.CancelCommand.CanExecute(null));
    }
}
