using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>«Сортировка: по версии» в «Установленных» сравнивает версии по числам, а не по тексту.</summary>
public class NaturalVersionComparerTests
{
    [Fact]
    public void Версии_сортируются_по_числам_текстовые_в_конце()
    {
        var versions = new[] { "10.0", "Unknown", "1.10", "9.1", "", "1.9", "< 1.0", "1.9.0.1", "2.0-beta" };

        var sorted = versions.OrderBy(v => v, NaturalVersionComparer.Instance).ToArray();

        Assert.Equal(new[] { "1.9", "1.9.0.1", "1.10", "2.0-beta", "9.1", "10.0", "", "< 1.0", "Unknown" }, sorted);
    }
}
