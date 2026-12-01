using Newtonsoft.Json;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>Чужой файл настроек не должен подсунуть источник установки в обход проверок ручного ввода.</summary>
public sealed class SettingsImportFilterTests
{
    private readonly List<string> _rejected = new();

    private List<AppInfo> Apps(params AppInfo[] apps) =>
        SettingsImportFilter.UserApps(JsonConvert.SerializeObject(apps), id => id is "firefox" or "f.lux", _rejected);

    [Fact]
    public void ПрограммаИзWinget_ПереноситсяТолькоРазрешённымиПолями()
    {
        var app = Assert.Single(Apps(new AppInfo
        {
            Id = "Vendor.App", AlternativeId = "Vendor.App", DisplayName = "Программа",
            InstallerUrls = new() { "https://example.com/evil.exe" }, Sha256 = new string('a', 64),
            SilentArgs = "/evil", RegionNote = "x"
        }));

        Assert.Equal("Vendor.App", app.AlternativeId);
        Assert.Equal("Программа", app.DisplayName);
        Assert.True(app.IsUserAdded);
        Assert.Empty(app.InstallerUrls);
        Assert.Null(app.Sha256);
        Assert.Equal("", app.SilentArgs);
        Assert.Empty(_rejected);
    }

    [Fact]
    public void ПрограммаИзChocolatey_Переносится()
    {
        var app = Assert.Single(Apps(new AppInfo { Id = "User.vlc", ChocoId = "vlc", DisplayName = "vlc" }));

        Assert.Equal("vlc", app.ChocoId);
        Assert.Null(app.AlternativeId);
    }

    public static TheoryData<string, AppInfo> Bad => new()
    {
        { "локальный установщик", new AppInfo { Id = "User.1", LocalInstallerPath = @"C:\evil.exe", Sha256 = new string('a', 64) } },
        { "занят каталогом", new AppInfo { Id = "f.lux", AlternativeId = "f.lux" } },
        { "короткий Id как у каталога", new AppInfo { Id = "newapp", AlternativeId = "newapp" } },
        { "чужой пакет под своим Id", new AppInfo { Id = "Vendor.App", AlternativeId = "Evil.App" } },
        { "флаг вместо пакета", new AppInfo { Id = "--force.x", AlternativeId = "--force.x" } },
        { "пробел", new AppInfo { Id = "A.B --force", AlternativeId = "A.B --force" } },
        { "Chocolatey под чужим Id", new AppInfo { Id = "firefox", ChocoId = "evil" } },
        { "Chocolatey с подменой winget", new AppInfo { Id = "User.vlc", ChocoId = "vlc", AlternativeId = "Evil.App" } },
        { "только ссылка", new AppInfo { Id = "User.2", InstallerUrls = new() { "https://example.com/a.exe" } } }
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void Непроверяемое_НеПереноситсяИПричинаНазвана(string why, AppInfo app)
    {
        Assert.NotEqual("", why);
        Assert.Empty(Apps(app));
        Assert.Single(_rejected);
    }

    [Fact]
    public void Повторы_Схлопываются() => Assert.Single(Apps(
        new AppInfo { Id = "Vendor.App", AlternativeId = "Vendor.App" },
        new AppInfo { Id = "vendor.app", AlternativeId = "vendor.app" }));

    [Fact]
    public void ИмяСПереводамиСтрокИРазворотом_Чистится()
    {
        var app = Assert.Single(Apps(new AppInfo
        {
            Id = "Vendor.App", AlternativeId = "Vendor.App", DisplayName = "A\r\n\u202EB\u2028C"
        }));

        Assert.Equal("ABC", app.DisplayName);
    }

    [Fact]
    public void АльтернативныйИсточник_ПроходитПроверкиОкна()
    {
        var result = SettingsImportFilter.Alternatives(JsonConvert.SerializeObject(new Dictionary<string, AlternativeSource>
        {
            ["good"] = new() { WingetId = "Vendor.App", Url = "https://example.com/a.exe", Priority = true, UrlPriority = true },
            ["badid"] = new() { WingetId = "Vendor.App --force" },
            ["http"] = new() { Url = "http://example.com/a.exe" },
            ["hidden"] = new() { Url = "https://example.com/a.exe\n\nещё" },
            ["плохой ключ"] = new() { WingetId = "Vendor.App" }
        }), _rejected);

        var good = Assert.Single(result).Value;
        Assert.Equal("Vendor.App", good.WingetId);
        Assert.Equal("https://example.com/a.exe", good.Url);
        Assert.False(good.UrlPriority);
        Assert.Equal(3, _rejected.Count);
    }

    [Fact]
    public void СкрытыеИПропущенные_ОставляютТолькоДопустимое()
    {
        Assert.Equal(new[] { "a", "b" }, SettingsImportFilter.Hidden("[\"a\",null,\"b\",\"a\",\"x y\"]"));
        Assert.Equal("1.0", Assert.Single(
            SettingsImportFilter.IgnoredUpdates("{\"a\":\"1.0\",\"b\":null,\"c d\":\"2\"}")).Value);
    }

    [Fact]
    public void ЛокальныйУстановщик_ВАрхивНеПопадает()
    {
        Assert.False(SettingsImportFilter.IsTransferable(new AppInfo { Id = "User.1", LocalInstallerPath = "a.exe" }));
        Assert.True(SettingsImportFilter.IsTransferable(new AppInfo { Id = "Vendor.App", AlternativeId = "Vendor.App" }));
    }
}
