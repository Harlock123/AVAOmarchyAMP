using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

/// <summary>The Linux desktop entry (install-desktop) and the icon the app carries.</summary>
public class DesktopEntryTests
{
    [Fact]
    public void TheEntry_RunsThePlayer_WithItsIcon_AndMatchesItsWindow()
    {
        var text = DesktopEntry.Text("/opt/amp/AVAOmarchyAMP", "/home/me/.local/share/icons/hicolor/512x512/apps/avaomarchyamp.png");
        var lines = text.Split('\n');
        Assert.Equal("[Desktop Entry]", lines[0]);
        Assert.Contains("Type=Application", lines);
        Assert.Contains("Name=AVAOmarchyAMP", lines);
        Assert.Contains("Exec=\"/opt/amp/AVAOmarchyAMP\" %U", lines);
        Assert.Contains("TryExec=/opt/amp/AVAOmarchyAMP", lines);
        Assert.Contains("Icon=/home/me/.local/share/icons/hicolor/512x512/apps/avaomarchyamp.png", lines);
        Assert.Contains("StartupWMClass=AVAOmarchyAMP", lines);
        Assert.Contains(lines, l => l.StartsWith("MimeType=") && l.Contains("audio/mpeg;") && l.EndsWith(';'));
        Assert.DoesNotContain('\r', text);
    }

    [Theory]
    [InlineData("/opt/My Music/amp", "\"/opt/My Music/amp\"")]
    [InlineData("/opt/a\"b/amp", "\"/opt/a\\\\\"b/amp\"")]          // " escaped, and that backslash once more
    [InlineData("/opt/$HOME/amp", "\"/opt/\\\\$HOME/amp\"")]
    [InlineData("/opt/100%/amp", "\"/opt/100%%/amp\"")]             // % starts a field code
    public void Exec_QuotesThePath_AsTheSpecSays(string path, string expected) =>
        Assert.Equal(expected, DesktopEntry.Quote(path));

    [Fact]
    public void Install_WritesTheEntryAndIcon_AndUninstallTakesThemAway()
    {
        var home = Directory.CreateTempSubdirectory();
        try
        {
            var written = DesktopEntry.Install(home.FullName, "/opt/amp/AVAOmarchyAMP", [1, 2, 3]);
            Assert.Equal([Path.Combine(home.FullName, "applications", "avaomarchyamp.desktop"),
                          Path.Combine(home.FullName, "icons", "hicolor", "512x512", "apps", "avaomarchyamp.png")], written);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(written[1]));
            Assert.Contains("Icon=" + written[1], File.ReadAllText(written[0]));

            DesktopEntry.Install(home.FullName, "/elsewhere/AVAOmarchyAMP", [4]);   // again, after moving: replaced
            Assert.Contains("TryExec=/elsewhere/AVAOmarchyAMP", File.ReadAllText(written[0]));

            Assert.Equal(written, DesktopEntry.Uninstall(home.FullName));
            Assert.False(File.Exists(written[0]));
            Assert.Empty(DesktopEntry.Uninstall(home.FullName));
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public void TheDataFolder_IsXdgDataHome_ElseLocalShare()
    {
        Assert.Equal("/data", DesktopEntry.DataHome("/data", "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome(null, "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome("relative/path", "/home/me")); // the spec ignores those
    }

    [Fact]
    public void TheCommands_AreTheEntrysOwn_NotSentToAPlayer_AndInTheHelp()
    {
        Assert.True(DesktopEntry.IsCommand(["install-desktop"]));
        Assert.True(DesktopEntry.IsCommand(["Uninstall-Desktop"]));
        Assert.False(DesktopEntry.IsCommand(["install-desktop.mp3"]));
        Assert.False(RemoteCli.IsCommand(["install-desktop"]));
        Assert.Contains("install-desktop", RemoteCli.Help("1.0"));
        Assert.Contains("uninstall-desktop", RemoteCli.Help("1.0"));
    }

    [Fact]
    public void TheApp_CarriesItsIcon()
    {
        var app = typeof(OmarchyAmp.Avalonia.Program).Assembly;
        using var png = app.GetManifestResourceStream("AppIcon.png");
        Assert.NotNull(png);
        var header = new byte[8];
        png.ReadExactly(header);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }
}
