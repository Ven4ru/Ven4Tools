using Ven4Tools.Models;
using Ven4Tools.Services;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>Защиты обновлений и импорта: решения по коду выхода и чужим процессам. winget не запускается.</summary>
public sealed class WingetGuardedRunTests
{
    [Theory]
    [InlineData(0, true, false)]
    [InlineData(3010, true, true)]
    [InlineData(unchecked((int)0x8A150109), true, true)]
    [InlineData(unchecked((int)0x8A150056), false, false)]
    public void Итог_ПоКодуВыхода(int code, bool ok, bool reboot)
    {
        var outcome = WingetGuardedRun.Describe(code);

        Assert.Equal(ok, outcome.Ok);
        Assert.Equal(reboot, outcome.Reboot);
        Assert.Equal(ok, outcome.Reason.Length == 0);
    }

    [Theory]
    [InlineData(1618, true)]
    [InlineData(unchecked((int)0x8A150102), true)]
    [InlineData(unchecked((int)0x8A150105), false)]
    [InlineData(0, false)]
    public void ЗанятыйWindowsInstaller_ПовторВКонце(int code, bool busy) =>
        Assert.Equal(busy, WingetGuardedRun.Describe(code).MsiBusy);

    [Theory]
    [InlineData(unchecked((int)0x8A150056), true)]
    [InlineData(unchecked((int)0x8A15007D), true)]
    [InlineData(unchecked((int)0x8A150014), false)]
    public void ОтказИзЗаПрав_ПовторБезАдминистратора(int code, bool retry) =>
        Assert.Equal(retry, WingetGuardedRun.NeedsUnelevated(code));

    [Fact]
    public void Остатки_ЧужойУстановкиНеСнимаются()
    {
        Assert.True(InstallerLockGuard.MayReleaseLeftovers(true, "winget завис"));
        Assert.True(InstallerLockGuard.MayReleaseLeftovers(true, null));
        // Установщик был занят ещё до нас.
        Assert.False(InstallerLockGuard.MayReleaseLeftovers(false, "winget завис"));
        // Упали именно на чужой установке.
        Assert.False(InstallerLockGuard.MayReleaseLeftovers(true, MsiExitCodes.Known[1618]));
    }

    [Fact]
    public void WingetБезПрав_СвойПроцессУзнаётсяПоКомандеИПакету()
    {
        var since = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        const string cmd = "\"C:\\Program Files\\WindowsApps\\winget.exe\" upgrade --id \"Spotify.Spotify\" --exact";

        Assert.True(UnelevatedWinget.IsOurs(cmd, since.AddSeconds(1), "upgrade", "Spotify.Spotify", since));
        // Запущен раньше нас, другой пакет, запрос списка, похожий идентификатор.
        Assert.False(UnelevatedWinget.IsOurs(cmd, since.AddMinutes(-1), "upgrade", "Spotify.Spotify", since));
        Assert.False(UnelevatedWinget.IsOurs(cmd, since, "upgrade", "Git.Git", since));
        Assert.False(UnelevatedWinget.IsOurs("winget.exe list --id Spotify.Spotify", since, "upgrade", "Spotify.Spotify", since));
        Assert.False(UnelevatedWinget.IsOurs("winget.exe upgrade --id Spotify.Spotify.Beta", since, "upgrade", "Spotify.Spotify", since));
        Assert.False(UnelevatedWinget.IsOurs(null, since, "upgrade", "Spotify.Spotify", since));
    }

    [Theory]
    [InlineData("  ██████▒▒▒▒  12.0 MB / 34.0 MB", "")]
    [InlineData("\r   - \r   \\ \rУстановка пакета", "Установка пакета")]
    [InlineData(null, "")]
    public void СтрокаВывода_БезПолосыХода(string? raw, string expected) =>
        Assert.Equal(expected, WingetGuardedRun.CleanLine(raw));

    [Fact]
    public void ФайлИмпорта_ПакетыИИсточники()
    {
        var packages = WingetImportFile.Parse("""
            {"Sources":[
              {"Packages":[{"PackageIdentifier":"7zip.7zip"},{"PackageIdentifier":"7ZIP.7zip"}],"SourceDetails":{"Name":"winget"}},
              {"Packages":[{"PackageIdentifier":"9NKSQGP7F2NH"}],"SourceDetails":{"Name":"msstore"}}]}
            """);

        Assert.Equal(new[] { "7zip.7zip", "9NKSQGP7F2NH" }, packages.Select(p => p.Id));
        Assert.Equal("msstore", packages[1].Source);
        Assert.Empty(WingetImportFile.Parse("{}"));
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(10, 90)]
    [InlineData(11, 180)]
    [InlineData(500, 720)]
    public void ПределИмпорта_РастётСоСписком(int packages, int minutes) =>
        Assert.Equal(minutes, WingetImportFile.HardLimit(packages).TotalMinutes);

    [Theory]
    [InlineData("pawnio", false)]
    [InlineData("presentmon", false)]
    [InlineData("winget:Some.App", false)]
    [InlineData("firefox", true)]
    public void История_ПереустановитьТолькоИзКаталога(string appId, bool can) =>
        Assert.Equal(can, new HistoryEntry { AppId = appId }.CanReinstall);

    [Fact]
    public void История_ОбновлениеНазваноОбновлением()
    {
        var entry = new HistoryEntry { Source = HistoryEntry.UpgradeSource, Success = true };

        Assert.Equal("обновлено", entry.ActionVerb.TrimEnd());
        Assert.Equal(12, entry.ActionVerb.Length);
        Assert.Equal("⬆ Обновление", entry.SourceLabel);
    }

    [Theory]
    [InlineData(true, 0, false, false, "❌ winget не ответил — список установленных не получен")]
    [InlineData(false, 5, true, false, "Обновлений нет")]
    [InlineData(false, 5, true, true, "Ничего не найдено. Измените поиск или фильтр.")]
    [InlineData(false, 5, false, true, "Ничего не найдено. Измените поиск или фильтр.")]
    public void Установленные_ПустойСписокОбъяснён(bool failed, int total, bool onlyUpdates, bool other, string text) =>
        Assert.Equal(text, InstalledViewModel.DescribeEmpty(failed, total, onlyUpdates, other));

    [Fact]
    public void Обзор_НепроверенноеНеНазываетсяПорядком()
    {
        Assert.Equal("Проверка ещё не выполнялась", OverviewViewModel.DescribeWindowsUpdate(-1, true).Status);
        Assert.Equal("Обновления проверены не полностью.", OverviewViewModel.DescribeSummary(false, false, notChecked: true));
        Assert.Equal("Ничего не требует внимания.", OverviewViewModel.DescribeSummary(false, false));
    }

    [Theory]
    [InlineData("Microsoft.AppInstaller", unchecked((int)0x80004004), true)]
    [InlineData("Microsoft.AppInstaller", unchecked((int)0x80004005), false)]
    [InlineData("7zip.7zip", unchecked((int)0x80004004), false)]
    public void SelfUpdateOutcome_WingetЗакрытРадиСебя_НеОшибка(string id, int code, bool ok)
    {
        var outcome = WingetGuardedRun.SelfUpdateOutcome(id, WingetGuardedRun.Describe(code));
        Assert.Equal(ok, outcome.Ok);
        Assert.Equal(ok, outcome.Reboot);
    }
}
