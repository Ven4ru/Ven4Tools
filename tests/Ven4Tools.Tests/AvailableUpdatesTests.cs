using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>Единый список обновлений: разбор, пропущенные версии, обрезанные идентификаторы. winget не запускается.</summary>
public sealed class AvailableUpdatesTests
{
    private static string Row(string name, string id, string version, string available) =>
        name.PadRight(26) + id.PadRight(28) + version.PadRight(11) + available.PadRight(11) + "winget";

    private static readonly string Output =
        "\r   - \r" + Row("Имя", "ИД", "Версия", "Доступно") + "\r\n" +
        new string('-', 84) + "\r\n" +
        Row("7-Zip 26.01 (x64)", "7zip.7zip", "26.01", "26.02") + "\r\n" +
        Row("Adobe Acrobat (64-bit)", "Adobe.Acrobat.Reader.64-…", "24.1", "25.1") + "\r\n" +
        "Название, которое шире своей колонки " + Row("", "Some.Vendor.App", "1.0", "2.0").TrimStart() + "\r\n" +
        "Доступны обновления: 3.\r\n";

    [Fact]
    public void Разбор_БерётИОбрезанныйИдентификатор_НеразборчивыеСчитаетОтдельно()
    {
        var parsed = AvailableUpdates.Parse(Output);

        Assert.Equal(new[] { "7zip.7zip", "Adobe.Acrobat.Reader.64-…" }, parsed.Entries.Select(e => e.WingetId));
        Assert.Equal("25.1", parsed.Entries[1].Available);
        Assert.Equal(1, parsed.Unreadable);
    }

    // Ширина колонки равна самому длинному значению: у единственной программы пробелы одиночные.
    private const string OneRow =
        "Name               Id                  Version          Available        Source\r\n" +
        "-------------------------------------------------------------------------------\r\n" +
        "Microsoft OneDrive Microsoft.OneDrive  26.101.1029.0006 26.212.1029.0006 winget\r\n";

    [Theory]
    [InlineData("Microsoft OneDrive Microsoft.OneDrive1 26.101.1029.0006 26.212.1029.0006 winget", "Microsoft.OneDrive1")]
    [InlineData("Microsoft OneDrive Microsoft.OneDriv… 26.101.1029.0006 26.212.1029.0006 winget", null)]
    public void Разбор_ЕдинственнаяСтрокаИзОдиночныхПробелов(string row, string? id)
    {
        string header = "Name               Id" + new string(' ', row.IndexOf(" 26.1") - 20) + "Version          Available        Source";
        var parsed = AvailableUpdates.Parse(header + "\r\n" + new string('-', 80) + "\r\n" + row + "\r\n1 upgrades available.\r\n");

        Assert.Equal(1, AvailableUpdates.CountOf(parsed, (_, _) => false));
        Assert.Equal(id ?? "Microsoft.OneDriv…", Assert.Single(parsed.Entries).WingetId);
        Assert.Equal("26.212.1029.0006", parsed.Entries[0].Available);
    }

    [Theory]
    [InlineData("Доступны обновления: 1.")]
    [InlineData("1 upgrades available.")]
    [InlineData("1 package(s) have version numbers that cannot be determined. Use --include-unknown to see all results.")]
    [InlineData("У 1 пакетов номера версий, которые невозможно определить. Используйте --include-unknown.")]
    public void Разбор_ПодписьПодТаблицей_НеСтрока(string footer)
    {
        Assert.Equal(1, AvailableUpdates.CountOf(AvailableUpdates.Parse(OneRow + footer + "\r\n"), (_, _) => false));
    }

    [Fact]
    public void Число_НеВключаетПропущенныеВерсии()
    {
        var parsed = AvailableUpdates.Parse(Output);

        Assert.Equal(3, AvailableUpdates.CountOf(parsed, (_, _) => false));
        Assert.Equal(2, AvailableUpdates.CountOf(parsed, (id, available) => id == "7zip.7zip" && available == "26.02"));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(-1, 0, true)]
    [InlineData(-1, 2, false)]
    [InlineData(unchecked((int)0x8A150014), 0, false)]
    [InlineData(unchecked((int)0x8A15002B), 0, false)]
    [InlineData(unchecked((int)0x8A15000F), 0, true)]
    [InlineData(unchecked((int)0x80072EE2), 0, true)]
    public void СбойПроверки_НеЧитаетсяКакВсёАктуально(int exitCode, int rows, bool failed) =>
        Assert.Equal(failed, AvailableUpdates.IsCheckFailed(exitCode, rows));

    [Theory]
    [InlineData("7zip.7zip", "7ZIP.7zip", true)]
    [InlineData("Mozilla.Firefox", "Mozilla.Firefox.ESR", false)]
    [InlineData("Mozilla.Fire…", "Mozilla.Firefox.ESR", true)]
    [InlineData("Mozilla.Firefox", "Mozilla.Fire…", true)]
    [InlineData("Adobe.Acrobat.…", "Adobe.Acro…", true)]
    [InlineData("Moz…", "Mozilla.Firefox", false)]
    public void ОбрезанныйИдентификатор_СравниваетсяПоНачалу(string a, string b, bool same) =>
        Assert.Equal(same, AvailableUpdates.SameId(a, b));

    [Fact]
    public void ПолныйИдентификатор_ТолькоЕдинственноеСовпадение()
    {
        Assert.Equal("Adobe.Acrobat.Reader.64-bit",
            AvailableUpdates.SingleFullId(new[] { "Adobe.Acrobat.Reader.64-bit", "Other.App" }, "Adobe.Acrobat.Reader.64-…"));
        Assert.Null(AvailableUpdates.SingleFullId(
            new[] { "Adobe.Acrobat.Reader.64-bit", "Adobe.Acrobat.Reader.64-bit.Beta" }, "Adobe.Acrobat.Reader.64-…"));
        // Имя опять обрезано: угадывать нельзя.
        Assert.Null(AvailableUpdates.SingleFullId(new[] { "Adobe.Acrobat.Reader.64-b…" }, "Adobe.Acrobat.Reader.64-…"));
    }

    [Fact]
    public void Поиск_ТочноеСовпадениеВажнееОбрезанного()
    {
        var entries = new[]
        {
            new AvailableUpdates.Entry("Mozilla.Fire…", "Firefox ESR", "1", "2"),
            new AvailableUpdates.Entry("Mozilla.Firefox", "Firefox", "3", "4")
        };

        Assert.Equal("4", AvailableUpdates.FindIn(entries, "Mozilla.Firefox")?.Available);
        Assert.Null(AvailableUpdates.FindIn(entries, "Git.Git"));
    }
}
