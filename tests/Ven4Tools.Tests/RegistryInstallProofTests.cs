using Ven4Tools.Services;

namespace Ven4Tools.Tests;

public class RegistryInstallProofTests
{
    [Theory]
    [InlineData("Yandex.Browser","YandexBrowser","Yandex","Yandex","26.6.0.1831")]
    [InlineData("7zip.7zip", "7-Zip", "7-Zip 26.02 (x64)", "Igor Pavlov", "26.02")]
    [InlineData("SumatraPDF.SumatraPDF","SumatraPDF","SumatraPDF","Krzysztof Kowalczyk","3.6.1")]
    [InlineData("Notepad++.Notepad++","Notepad++","Notepad++ (64-bit x64)","Notepad++ Team","8.9.6.4")]
    [InlineData("voidtools.Everything","Everything","Everything 1.4.1.1032 (x64)","voidtools","1.4.1.1032")]
    [InlineData("VideoLAN.VLC","VLC media player","VLC media player","VideoLAN","3.0.23")]
    [InlineData("Greenshot.Greenshot","Greenshot_is1","Greenshot 1.3.315","Greenshot","1.3.315")]
    [InlineData("HandBrake.HandBrake","HandBrake","HandBrake 1.11.2","","1.11.2")]
    [InlineData("Audacity.Audacity","Audacity_is1","Audacity 3.7.8","Audacity Team","3.7.8")]
    [InlineData("OpenJS.NodeJS","{16ACB226-F825-4982-A438-4E2A4D52BC44}","Node.js","Node.js Foundation","26.4.0")]
    [InlineData("RARLab.WinRAR","WinRAR archiver","WinRAR 7.23 (64-разрядная)","win.rar GmbH","7.23.0")]
    public void ExactIdentityRequired(string id,string key,string name,string publisher,string version)
    {
        Assert.True(RegistryInstallProof.Matches(id,key,name,publisher,version));
        Assert.False(RegistryInstallProof.Matches(id,key+"-other",name,publisher,version));
        Assert.False(RegistryInstallProof.Matches(id,key,name+" plugin",publisher,version));
        Assert.False(RegistryInstallProof.Matches(id,key,name,publisher+" other",version));
        Assert.False(RegistryInstallProof.Matches(id,key,name,publisher,""));
        Assert.False(RegistryInstallProof.Matches("User.unknown",key,name,publisher,version));
    }

    [Theory]
    [InlineData("Yandex", "26.6.0.1831", true, true)]
    [InlineData("Yandex", "26.6.0.1831", false, false)]
    [InlineData("Yandex", "26.5.0.1831", true, false)]
    [InlineData("Yandex helper", "26.6.0.1831", true, false)]
    [InlineData(null, null, true, false)]
    public void BrowserProofRequiresVersionProductAndSignature(string? name, string? version, bool trusted, bool expected)
    {
        Assert.Equal(expected, RegistryInstallProof.MatchesBrowser("26.6.0.1831", name, version, trusted));
    }
}
