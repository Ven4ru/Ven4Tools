using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>Имя программы в Windows по ID пакета: в каталоге оно короче, а деинсталлятор ищет точное.</summary>
public sealed class InstalledNameTests
{
    private const string Output =
        "Имя                       ИД            Версия\r\n" +
        "-------------------------------------------------\r\n" +
        "7-Zip 26.02 (x64 edition) 7zip.7zip     26.02\r\n";

    [Fact]
    public void Имя_БерётсяИзТаблицы() =>
        Assert.Equal("7-Zip 26.02 (x64 edition)", InstalledAppsService.ParseFirstName(Output, "7zip.7zip"));

    [Fact]
    public void ДругойПакет_Null() => Assert.Null(InstalledAppsService.ParseFirstName(Output, "Mozilla.Firefox"));

    [Fact]
    public void ОбрезанноеИмя_Null() =>
        Assert.Null(InstalledAppsService.ParseFirstName(
            "Имя          ИД        Версия\r\n--------------------------\r\n7-Zip 26.0… 7zip.7zip 26.02\r\n", "7zip.7zip"));

    [Fact]
    public void БезТаблицы_Null() => Assert.Null(InstalledAppsService.ParseFirstName("нет пакета", "7zip.7zip"));
}
