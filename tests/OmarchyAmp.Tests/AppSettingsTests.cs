using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class AppSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("omarchyamp-settings").FullName;
    private string PathIn(string name) => Path.Combine(_dir, "sub", name);

    [Fact]
    public void Settings_round_trip()
    {
        var path = PathIn("settings.json");
        var eq = new EqualizerSettings(false, -3, EqualizerPreset.Find("Jazz")!.GainsDb, "Jazz");
        new AppSettings { Volume = 0.4, Visualizer = "Scope", EqualizerVisible = true, Equalizer = eq, Mono = true, Speed = 1.25 }.Save(path);

        var back = AppSettings.Load(path);
        Assert.Equal(0.4, back.Volume);
        Assert.Equal("Scope", back.Visualizer);
        Assert.True(back.EqualizerVisible);
        Assert.False(back.Equalizer.Enabled);
        Assert.Equal(-3, back.Equalizer.PreampDb);
        Assert.Equal(eq.GainsDb, back.Equalizer.GainsDb);
        Assert.True(back.Mono);
        Assert.Equal(1.25, back.Speed);
    }

    [Fact]
    public void Missing_or_broken_files_give_defaults()
    {
        Assert.Equal(0.8, AppSettings.Load(PathIn("none.json")).Volume);
        var broken = Path.Combine(_dir, "broken.json");
        File.WriteAllText(broken, "{ not json");
        Assert.Equal(EqualizerSettings.Flat.GainsDb, AppSettings.Load(broken).Equalizer.GainsDb);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
