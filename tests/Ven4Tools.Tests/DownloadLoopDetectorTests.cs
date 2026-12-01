using System.Collections.Generic;
using System.Linq;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

public sealed class DownloadLoopDetectorTests
{
    private const long Mb = 1024 * 1024;

    private static Dictionary<string, long> Size(string name, long mb) => new() { [name] = mb * Mb };

    private static string? Run(params long[] sizesMb)
    {
        var d = new DownloadLoopDetector();
        string? reason = null;
        foreach (long mb in sizesMb)
            reason ??= d.Observe(Size("pkg", mb));
        return reason;
    }

    [Fact]
    public void РостБезПовторов_НеПрерывает() => Assert.Null(Run(0, 50, 180, 400, 761, 761, 761));

    [Fact]
    public void ОдинПовтор_ОбычныйОбрыв_НеПрерывает() => Assert.Null(Run(0, 300, 761, 0, 40, 300, 761));

    [Fact]
    public void ДваПовтора_Прерывает()
    {
        string? reason = Run(0, 300, 761, 0, 40, 300, 761, 5, 60);
        Assert.NotNull(reason);
        Assert.Contains("2", reason);
    }

    [Fact]
    public void УдалениеПослеУстановки_НеПовтор() => Assert.Null(Run(0, 300, 761, 761, 0, 0, 0));

    [Fact]
    public void МелкиеФайлы_НеСчитаются() => Assert.Null(Run(0, 3, 0, 3, 0, 3, 0, 3));

    [Fact]
    public void ЗависимостиВСвоихПапках_НеПовтор()
    {
        var d = new DownloadLoopDetector();
        foreach (var step in new[] { Size("a", 50), Size("b", 60), Size("c", 70), Size("d", 80) })
            Assert.Null(d.Observe(step));
    }

    [Fact]
    public void ОстаткиПрошлыхЗагрузок_НеМешают()
    {
        var d = new DownloadLoopDetector();
        foreach (long mb in new long[] { 0, 200, 0, 200, 0, 200 }.Take(3))
            Assert.Null(d.Observe(new Dictionary<string, long> { ["old"] = 500 * Mb, ["pkg"] = mb * Mb }));
    }
}
