using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>
/// Одну службу (DiagTrack) отключают два твика «Очистки»: откат одного не включает её, пока
/// применён второй, а последний возвращает настоящее «как было». Службы подменены.
/// </summary>
public sealed class DebloatSharedServiceTests : IDisposable
{
    private sealed class FakeSystem : IDebloatSystemState
    {
        public Dictionary<string, int> Services { get; } = new() { ["DiagTrack"] = 2 };
        public (bool Exists, int Value) ReadDword(string path, string name) => (false, 0);
        public bool WriteDword(string path, string name, int value) => true;
        public bool DeleteValue(string path, string name) => true;
        public int? ReadServiceStartMode(string service) => Services.TryGetValue(service, out int m) ? m : null;
        public Task<bool> SetServiceStartModeAsync(string service, int mode, CancellationToken ct)
        {
            Services[service] = mode;
            return Task.FromResult(true);
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "v4t-svc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSystem _system = new();
    private readonly DebloatUndoService _undo;

    public DebloatSharedServiceTests() => _undo = new DebloatUndoService(Path.Combine(_dir, "debloat_undo.json"), _system);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Apply(string id)
    {
        Assert.True(_undo.Capture(id, Array.Empty<DebloatRegistryChange>(), "DiagTrack"));
        _system.Services["DiagTrack"] = 4;
    }

    [Theory]
    [InlineData("diag_track", "svc_diagtrack")]
    [InlineData("svc_diagtrack", "diag_track")]
    public async Task СлужбуВозвращаетПоследнийТвик(string first, string second)
    {
        Apply("diag_track");
        Apply("svc_diagtrack");

        Assert.True(await _undo.UndoAsync(first));
        Assert.Equal(4, _system.Services["DiagTrack"]);      // второй твик ещё применён
        Assert.False(_undo.CanUndo(first));

        Assert.True(await _undo.UndoAsync(second));
        Assert.Equal(2, _system.Services["DiagTrack"]);
        Assert.Empty(_undo.RecordedTweaks());
    }

    // Файлы прежних версий: второй твик запомнил уже отключённую службу.
    [Fact]
    public async Task СтарыйФайл_НастоящееКакБылоНеТеряется()
    {
        Directory.CreateDirectory(_dir);
        object Record(DateTime when, int mode) => new
        {
            AppliedUtc = when,
            Registry = Array.Empty<object>(),
            Services = new object[] { new { Name = "DiagTrack", StartMode = mode } }
        };
        File.WriteAllText(Path.Combine(_dir, "debloat_undo.json"), System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["diag_track"] = Record(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 2),
            ["svc_diagtrack"] = Record(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), 4),
        }));
        _system.Services["DiagTrack"] = 4;

        Assert.True(await _undo.UndoAsync("diag_track"));
        Assert.True(await _undo.UndoAsync("svc_diagtrack"));

        Assert.Equal(2, _system.Services["DiagTrack"]);
    }
}
