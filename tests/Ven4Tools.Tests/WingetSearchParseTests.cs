using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>Разбор «winget search». winget не запускается.</summary>
public sealed class WingetSearchParseTests
{
    private const string Spinner = "\r   - \r   \\ \r                    \r";

    [Fact]
    public void ЕдинственныйПакет_ПробелыОдиночные_Находится()
    {
        var found = WingetService.ParseSearch(Spinner +
            "Name      Id                  Version\r\n" +
            "-----------------------------------------\r\n" +
            "Rainmeter Rainmeter.Rainmeter 4.5.28.3936\r\n");

        var pkg = Assert.Single(found);
        Assert.Equal(("Rainmeter", "Rainmeter.Rainmeter", "4.5.28.3936"), (pkg.Name, pkg.Id, pkg.Version));
    }

    [Fact]
    public void Несколько_СамаяДлиннаяСтрокаНеТеряется_ПовторыУбраны()
    {
        var found = WingetService.ParseSearch(
            "Имя                 ИД                  Версия Совпадение\r\n" +
            "---------------------------------------------------------\r\n" +
            "Some Long Name Here Vendor.LongIdentifi 1.2    Tag: video\r\n" +
            "Short               Vendor.Short        10.0   Tag: video\r\n" +
            "Short               Vendor.Short        10.0   Tag: video\r\n" +
            "Store App           9NBLGGH4NNS1        Unknown\r\n" +
            "<дополнительные записи обрезаны из-за ограничения результатов>\r\n");

        Assert.Equal(new[] { "Vendor.LongIdentifi", "Vendor.Short" }, found.Select(p => p.Id));
        Assert.Equal("1.2", found[0].Version);
    }

    [Fact]
    public void СдвинутаяШирокимиЗнакамиСтрока_БерётсяПоДвумПробелам()
    {
        var found = WingetService.ParseSearch(
            "Name              Id             Version\r\n" +
            "----------------------------------------\r\n" +
            "腾讯视频  Tencent.TencentVideo  11.0\r\n" +
            "网易云音乐 NetEase.CloudMusic  3.1\r\n");

        Assert.Equal("Tencent.TencentVideo", Assert.Single(found).Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("No package found matching input criteria.\r\n")]
    public void НетТаблицы_Пусто(string output) => Assert.Empty(WingetService.ParseSearch(output));
}
