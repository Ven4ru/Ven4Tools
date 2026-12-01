using Microsoft.Win32;
using Ven4Tools.Launcher.Services;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

/// <summary>
/// «Автозагрузка» и «Персонализация» видят одну отметку: включение снимает «выключено», показ её
/// учитывает; пропавшая запись автозапуска возвращается; откат и «Применить» не теряют «как было».
/// Реестр и запуск программ подменены.
/// </summary>
public sealed class StartupApprovedMarkTests : IDisposable
{
    private const string ApprovedRun = StartupItemsService.ApprovedRoot + @"\Run";

    private sealed class FakeRegistry : IThemeRegistry
    {
        public int Build => 26200;
        public Dictionary<string, (RegistryValueKind Kind, object Data)> Values { get; } = new();
        public (RegistryValueKind Kind, object Data)? Read(string key, string name) => Values.TryGetValue(key + "|" + name, out var v) ? v : null;
        public void Write(string key, string name, RegistryValueKind kind, object data) => Values[key + "|" + name] = (kind, data);
        public void Delete(string key, string name) => Values.Remove(key + "|" + name);
        public void NotifyColors() { }
    }

    private sealed class FakeHost : IStartMenuHost
    {
        public void Install(string source, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
        public bool Start(string exe, string arguments) => true;
        public void Stop() { }
        public bool Show() => true;
    }

    private sealed class FakeTaskbar : ITaskbarSystem
    {
        public int Build => 26200;
        public Dictionary<string, int> Values { get; } = new();
        public bool Deny { get; set; }
        public bool AutoHide { get; set; }
        public int? ReadDword(string key, string name) => Values.TryGetValue(key + "|" + name, out var v) ? v : null;
        public void WriteDword(string key, string name, int value)
        {
            if (Deny) throw new UnauthorizedAccessException("тест: Windows не дала");
            Values[key + "|" + name] = value;
        }
        public void DeleteValue(string key, string name) => Values.Remove(key + "|" + name);
        public void NotifyChanged() { }
        public void RestartExplorer() { }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "v4t-approved-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _reg = new();
    private readonly StartMenuService _start;

    public StartupApprovedMarkTests()
    {
        string source = Path.Combine(_dir, "client", StartMenuService.Exe);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "exe");
        _start = new StartMenuService(Path.Combine(_dir, "start_menu.json"), _reg, new FakeHost(),
            Path.Combine(_dir, "profile", StartMenuService.Exe), source);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Mark(bool enabled) => _reg.Write(ApprovedRun, StartMenuService.RunName, RegistryValueKind.Binary,
        StartupItemsService.BuildApprovedValue(enabled, DateTime.UtcNow));

    [Fact]
    public void ВыключеноВАвтозагрузке_Видно_ИСнимаетсяПовторнымВключением()
    {
        _start.Enable(winKey: false);
        Assert.False(_start.AutostartOff);

        Mark(enabled: false);
        Assert.True(_start.AutostartOff);

        _start.Enable(winKey: false);
        Assert.False(_start.AutostartOff);
        Assert.Null(_reg.Read(ApprovedRun, StartMenuService.RunName));
    }

    [Fact]
    public void ОтметкаВключено_НеСчитаетсяВыключенной()
    {
        _start.Enable(winKey: false);
        Mark(enabled: true);
        Assert.False(_start.AutostartOff);
    }

    [Fact]
    public void ЗаписьАвтозапускаПропала_Возвращается_АУВыключенногоНет()
    {
        _start.RefreshCopyIfStale();
        Assert.Null(_reg.Read(StartMenuService.RunKey, StartMenuService.RunName));

        _start.Enable(winKey: true);
        _reg.Delete(StartMenuService.RunKey, StartMenuService.RunName);
        _start.RefreshCopyIfStale();

        Assert.EndsWith(StartMenuService.WinKeyArg, _reg.Read(StartMenuService.RunKey, StartMenuService.RunName)?.Data as string);
    }

    // Виджеты после обновления Windows: первое «Применить» прошло, второе Windows не дала.
    [Fact]
    public void ОтказПриПовторномПрименении_НеТеряетПрежнийОткат()
    {
        var sys = new FakeTaskbar();
        var service = new TaskbarStartService(Path.Combine(_dir, "taskbar_undo.json"), sys);
        var setting = service.Available.First(s => s.Id != TaskbarStartService.AutoHideId
            && s.Choices.Count() > 1 && s.Choices.Any(c => c.Value != s.Default));
        int other = setting.Choices.First(c => c.Value != setting.Default).Value;

        Assert.Empty(service.Apply(new Dictionary<string, int> { [setting.Id] = other }).Blocked);
        Assert.True(service.IsChanged(setting));

        sys.Deny = true;
        var r = service.Apply(new Dictionary<string, int> { [setting.Id] = setting.Choices.First(c => c.Value != other).Value });

        Assert.Single(r.Blocked);
        Assert.True(service.IsChanged(setting));
    }

    [Fact]
    public void ОтказПриПервомПрименении_ЗаписиНеОставляет()
    {
        var sys = new FakeTaskbar { Deny = true };
        var service = new TaskbarStartService(Path.Combine(_dir, "taskbar_undo.json"), sys);
        var setting = service.Available.First(s => s.Id != TaskbarStartService.AutoHideId && s.Choices.Any(c => c.Value != s.Default));

        Assert.Single(service.Apply(new Dictionary<string, int> { [setting.Id] = setting.Choices.First(c => c.Value != setting.Default).Value }).Blocked);
        Assert.False(service.HasUndo);
    }

    [Fact]
    public void ОткатПерсонализации_ДействиеПослеШагов_ВызываетсяИСбоюНеПоддаётся()
    {
        var calls = new List<string>();
        var revert = new PersonalizationRevert(
            new[] { new PersonalizationRevert.Step("a", () => { calls.Add("a"); return true; }) },
            () => { calls.Add("после"); throw new IOException("тест"); });

        Assert.Equal(0, revert.RevertAll().ExitCode);
        Assert.Equal(new[] { "a", "после" }, calls);
    }

    [Theory]
    [InlineData("start_menu.json", "{\"Enabled\":true}", true)]
    [InlineData("start_menu.json", "{\"Enabled\":false}", false)]
    [InlineData("taskbar_theme.json", "{\"ColorUndo\":{},\"LeftUndo\":null,\"Ears\":false}", false)]
    [InlineData("taskbar_theme.json", "{\"ColorUndo\":{},\"LeftUndo\":null,\"Ears\":true}", true)]
    [InlineData("taskbar_undo.json", "{}", false)]
    [InlineData("personalization_undo.json", "{\"Sounds\":{}}", true)]
    [InlineData("personalization_undo.json", "не json", true)]
    public void Лаунчер_ЗнаетЕстьЛиЧтоОткатывать(string file, string json, bool expected)
    {
        string data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, file), json);

        Assert.Equal(expected, PersonalizationRevertRunner.HasSavedState(data));
        // Клиента нет: при записях «как было» деинсталлятор спросит (код 2), без них — нет (0).
        Assert.Equal(expected ? 2 : 0, PersonalizationRevertRunner.Run(data));
    }
}
