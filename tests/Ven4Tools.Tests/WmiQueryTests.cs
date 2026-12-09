using System.Management;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>
/// WMI-запросы диагностики идут со сроком: без него зависший поставщик хранилища
/// держал «Здоровье дисков» и «Проверку системы» в вечном ожидании.
/// </summary>
public class WmiQueryTests
{
    [Fact]
    public void WithTimeout_ЗадаётСрокЗапроса()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor").WithTimeout();

        Assert.Equal(WmiQuery.Timeout, searcher.Options.Timeout);
        Assert.True(WmiQuery.Timeout > TimeSpan.Zero && WmiQuery.Timeout <= TimeSpan.FromMinutes(1));
    }
}
