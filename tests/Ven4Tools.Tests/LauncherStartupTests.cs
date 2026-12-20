using System.Xml.Linq;

namespace Ven4Tools.Tests;

public sealed class LauncherStartupTests
{
    [Fact]
    public void LocalInstallationDoesNotInheritAnAutomaticWpfWindow()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Ven4Tools.sln")))
            root = root.Parent;

        Assert.NotNull(root);
        var app = XDocument.Load(Path.Combine(root.FullName, "Ven4Tools.Launcher", "App.xaml"));
        // StartupUri in App.xaml opens a second window even if OnStartup
        // returns after scheduling the silent local archive installation.
        Assert.Null(app.Root!.Attribute("StartupUri"));
        Assert.DoesNotContain(app.Root.Elements(), e => e.Name.LocalName == "Application.StartupUri");
    }
}
