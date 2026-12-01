using Microsoft.Win32;
using Ven4Tools.Services;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>
/// Регион на время установки Office: один путь возврата и для штатного конца, и для сбоя.
/// Реестр подменён — настоящий регион не трогается.
/// </summary>
public sealed class OfficeRegionRecoveryTests : IDisposable
{
    private const string Geo = @"Control Panel\International\Geo";
    private const string Ecs = @"Software\Microsoft\Office\16.0\Common\ExperimentConfigs\Ecs";

    private sealed class FakeRegistry : IThemeRegistry
    {
        public int Build => 26200;
        public bool FailRead { get; set; }
        public string? FailWriteOf { get; set; }
        public Dictionary<string, object> Values { get; } = new();
        public (RegistryValueKind Kind, object Data)? Read(string key, string name)
        {
            if (FailRead) throw new UnauthorizedAccessException("тест: нет доступа");
            return Values.TryGetValue(key + "|" + name, out var v) ? (RegistryValueKind.String, v) : null;
        }
        public void Write(string key, string name, RegistryValueKind kind, object data)
        {
            if (name == FailWriteOf) throw new UnauthorizedAccessException("тест: нет доступа");
            Values[key + "|" + name] = data;
        }
        public void Delete(string key, string name) => Values.Remove(key + "|" + name);
        public void NotifyColors() { }
        public string? Get(string key, string name) => Values.TryGetValue(key + "|" + name, out var v) ? v as string : null;
        public void SetUs()
        {
            Values[Geo + "|Name"] = "US"; Values[Geo + "|Nation"] = "244"; Values[Ecs + "|CountryCode"] = "std::wstring|US";
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "v4t-region-" + Guid.NewGuid().ToString("N"));
    private string Marker => Path.Combine(_dir, "region_backup.json");
    private readonly FakeRegistry _reg = new();

    public OfficeRegionRecoveryTests()
    {
        Directory.CreateDirectory(_dir);
        _reg.Values[Geo + "|Name"] = "RU";
        _reg.Values[Geo + "|Nation"] = "203";
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ПодменаИВозврат_КакБыло_МаркерУдалён()
    {
        Assert.True(OfficeRegionRecoveryService.SaveCurrent(Marker, _reg));
        _reg.SetUs();

        Assert.Equal(OfficeRegionRecoveryService.RestoreResult.Restored, OfficeRegionRecoveryService.Restore(Marker, _reg));

        Assert.Equal("RU", _reg.Get(Geo, "Name"));
        Assert.Equal("203", _reg.Get(Geo, "Nation"));
        Assert.Null(_reg.Get(Ecs, "CountryCode"));   // значения не было — убрано
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void ВозвратНеПолностью_МаркерОстаётся_СледующийВозвратДоводитДоКонца()
    {
        OfficeRegionRecoveryService.SaveCurrent(Marker, _reg);
        _reg.SetUs();
        _reg.FailWriteOf = "Nation";

        Assert.Equal(OfficeRegionRecoveryService.RestoreResult.Partial, OfficeRegionRecoveryService.Restore(Marker, _reg));
        Assert.True(File.Exists(Marker));

        _reg.FailWriteOf = null;
        Assert.Equal(OfficeRegionRecoveryService.RestoreResult.Restored, OfficeRegionRecoveryService.Restore(Marker, _reg));
        Assert.Equal("203", _reg.Get(Geo, "Nation"));
    }

    [Fact]
    public void МаркерПрошлойУстановки_НеПерезаписываетсяПодменённымРегионом()
    {
        OfficeRegionRecoveryService.SaveCurrent(Marker, _reg);
        _reg.SetUs();
        string before = File.ReadAllText(Marker);
        _reg.FailWriteOf = "Nation";

        Assert.False(OfficeRegionRecoveryService.SaveCurrent(Marker, _reg));
        Assert.Equal(before, File.ReadAllText(Marker));

        // Мешать перестало: прежний регион вернулся и записан заново как исходный.
        _reg.FailWriteOf = null;
        Assert.True(OfficeRegionRecoveryService.SaveCurrent(Marker, _reg));
        Assert.Equal(before, File.ReadAllText(Marker));
    }

    [Fact]
    public void РегионНеПрочитался_ПодменаОтказана()
    {
        _reg.FailRead = true;

        Assert.False(OfficeRegionRecoveryService.SaveCurrent(Marker, _reg));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void ИспорченныйМаркер_Откладывается_ИНеЗапрещаетУстановкуНавсегда()
    {
        File.WriteAllText(Marker, "не json");

        Assert.Equal(OfficeRegionRecoveryService.RestoreResult.NoMarker, OfficeRegionRecoveryService.Restore(Marker, _reg));
        Assert.Equal("не json", File.ReadAllText(Marker + ".bad"));
        Assert.Equal("RU", _reg.Get(Geo, "Name"));
        Assert.True(OfficeRegionRecoveryService.SaveCurrent(Marker, _reg));
    }

    [Theory]
    [InlineData("ProPlus2024Retail", true)]
    [InlineData("proplus2024retail", true)]
    [InlineData("O365ProPlusRetail", false)]
    public void УстановленСчитаетсяТолькоВыбранныйПродукт(string productId, bool expected) =>
        Assert.Equal(expected, OfficeViewModel.IsProductInstalled(new InstalledOfficeInfo
        {
            Kind = OfficeInstallationKind.ClickToRun,
            ProductIds = new[] { "VisioPro2024Retail", "ProPlus2024Retail" }
        }, productId));

    [Fact]
    public void ОфисНеНайден_НеУстановлен() =>
        Assert.False(OfficeViewModel.IsProductInstalled(InstalledOfficeInfo.None, "ProPlus2024Retail"));
}
