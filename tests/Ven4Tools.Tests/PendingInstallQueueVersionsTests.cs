using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>Продолжение набора после перезагрузки ставит выбранные версии, а не последние.</summary>
public sealed class PendingInstallQueueVersionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "v4t-queue-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public PendingInstallQueueVersionsTests() => _path = Path.Combine(_dir, "pending_install.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private PendingInstallQueue Queue() => new(_path);

    [Fact]
    public void ВыбраннаяВерсия_ПереживаетПерезагрузку()
    {
        Queue().Begin(new[] { "firefox", "7zip" }, null, new Dictionary<string, string> { ["firefox"] = "120.0" });

        var queue = Queue();
        var pending = queue.Load(DateTime.UtcNow)!;

        Assert.Equal("120.0", pending.Versions["FIREFOX"]);
        Assert.Single(pending.Versions);
        Assert.Equal("120.0", queue.VersionsFor(pending.AppIds)["firefox"]);
    }

    [Fact]
    public void ПослеУстановкиОдной_ВерсииОстальныхОстаются()
    {
        Queue().Begin(new[] { "firefox", "7zip" }, null,
            new Dictionary<string, string> { ["firefox"] = "120.0", ["7zip"] = "22.01" });
        Queue().MarkDone("firefox");

        Assert.Equal("22.01", Assert.Single(Queue().Load(DateTime.UtcNow)!.Versions).Value);
    }

    [Fact]
    public void ФайлПрежнегоКлиента_ЧитаетсяБезВерсий()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path,
            $"{{\"AppIds\":[\"firefox\"],\"InstallDrive\":\"D:\",\"StartedUtc\":\"{DateTime.UtcNow:o}\"}}");

        var pending = Queue().Load(DateTime.UtcNow)!;

        Assert.Equal(new[] { "firefox" }, pending.AppIds);
        Assert.Equal("D:", pending.InstallDrive);
        Assert.Empty(pending.Versions);
    }

    [Fact]
    public void НедопустимаяВерсия_ОтбрасываетсяАПрограммаОстаётся()
    {
        Queue().Begin(new[] { "firefox", "7zip" }, null,
            new Dictionary<string, string> { ["firefox"] = "--force", ["7zip"] = "1 --force", ["чужая"] = "1.0" });

        var pending = Queue().Load(DateTime.UtcNow)!;

        Assert.Equal(new[] { "firefox", "7zip" }, pending.AppIds);
        Assert.Empty(pending.Versions);
    }

    [Fact]
    public void ДругоеЗаданиеСТемиЖеПрограммами_ВерсийОчередиНеПолучает()
    {
        Queue().Begin(new[] { "firefox" }, null, new Dictionary<string, string> { ["firefox"] = "120.0" });
        var queue = Queue();
        queue.Load(DateTime.UtcNow);

        Assert.Empty(queue.VersionsFor(new[] { "firefox" }));
    }
}
