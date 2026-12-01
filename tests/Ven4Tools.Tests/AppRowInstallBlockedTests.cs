using System.Threading.Tasks;
using Ven4Tools.Models;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>Список и окно карточки блокируют установку по одному правилу (замечание 29.11.2026: AIMP).</summary>
public sealed class AppRowInstallBlockedTests
{
    private static AppRowViewModel Row(AppRowViewModel.RowAvailability availability) =>
        new(new AppInfo { Id = "example-app", DisplayName = "Example" }) { Availability = availability };

    private static AppCardViewModel Card(AppRowViewModel row) => new(row, _ => Task.FromResult(true), "C:");

    [Theory]
    [InlineData(AppRowViewModel.RowAvailability.Unavailable)]
    [InlineData(AppRowViewModel.RowAvailability.RegionBlocked)]
    public void Недоступно_КарточкаНеДаётУстановить_ИОбъясняетПричину(AppRowViewModel.RowAvailability availability)
    {
        var card = Card(Row(availability));

        Assert.False(card.InstallCommand.CanExecute(null));
        Assert.NotEqual("", card.InstallBlockedReason);
    }

    [Theory]
    [InlineData(AppRowViewModel.RowAvailability.Available)]
    [InlineData(AppRowViewModel.RowAvailability.Checking)]
    [InlineData(AppRowViewModel.RowAvailability.Unknown)]
    public void НетОтказа_КарточкаДаётУстановить(AppRowViewModel.RowAvailability availability)
    {
        var card = Card(Row(availability));

        Assert.True(card.InstallCommand.CanExecute(null));
        Assert.Equal("", card.InstallBlockedReason);
    }

    [Fact]
    public void Недоступно_ПереустановкаЗапрещена_ЧтобыНеОстатьсяБезПрограммы()
    {
        var row = Row(AppRowViewModel.RowAvailability.Unavailable);
        row.IsInstalled = true;

        Assert.False(Card(row).ReinstallCommand.CanExecute(null));
    }

    [Fact]
    public void ТолькоЧтоУстановлено_КарточкаНеПредлагаетСтавитьСнова()
    {
        var row = Row(AppRowViewModel.RowAvailability.Available);
        row.JustInstalled = true;
        var card = Card(row);

        Assert.False(card.InstallCommand.CanExecute(null));
        Assert.NotEqual("", card.InstallBlockedReason);
    }

    [Fact]
    public void ОткрытаяКарточка_УзнаётОСменеДоступности()
    {
        var row = Row(AppRowViewModel.RowAvailability.Checking);
        var card = Card(row);
        bool raised = false;
        card.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(AppCardViewModel.InstallBlockedReason);

        row.Availability = AppRowViewModel.RowAvailability.Unavailable;

        Assert.True(raised);
        Assert.False(card.InstallCommand.CanExecute(null));
    }
}
