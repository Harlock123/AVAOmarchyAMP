using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class ThemePaletteTests
{
    [Fact]
    public void Reads_an_omarchy_colors_toml()
    {
        var p = ThemePalette.FromColorsToml("""
            mode = "light"
            accent = "#FF8800"
            background = "#fff"
            # comment
            green = "#00ff00"
            red = "not a colour"
            """);
        Assert.False(p.Dark);
        Assert.Equal("#ff8800", p.Accent);
        Assert.Equal("#ffffff", p.Background);
        Assert.Equal("#00ff00", p.BarLow);
        Assert.Equal(ThemePalette.Default.BarHigh, p.BarHigh); // invalid values keep the default
    }

    [Fact]
    public void Formats_times() 
    {
        Assert.Equal("3:07", TimeText.Format(TimeSpan.FromSeconds(187)));
        Assert.Equal("1:02:03", TimeText.Format(new TimeSpan(1, 2, 3)));
        Assert.Equal("-0:05", TimeText.Format(TimeSpan.FromSeconds(5), negative: true));
    }
}
