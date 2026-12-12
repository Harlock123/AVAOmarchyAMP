using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class ThemeChoiceTests
{
    [Fact]
    public void Every_theme_is_readable_on_every_surface_the_player_uses()
    {
        var problems = new List<string>();
        foreach (var t in BuiltInThemes.All.Append(ThemePalette.Default))
        {
            void Check(string what, string fore, string back, double at)
            {
                var c = BuiltInThemes.Contrast(fore, back);
                if (c < at) problems.Add($"{t.Name}: {what} contrast {c:0.00} < {at}");
            }
            foreach (var (surface, back) in new[] { ("window", t.Background), ("panel", t.DarkBackground), ("button", t.LighterBackground), ("selected row", t.Selection) })
            {
                Check($"text on {surface}", t.Foreground, back, 4.5);
                Check($"bright text on {surface}", t.BrightForeground, back, 4.5);
                Check($"dim text on {surface}", t.DimForeground, back, 3);
                Check($"accent on {surface}", t.Accent, back, 3);
            }
            // The visualizer's bars and caps sit on the window colour.
            foreach (var (bar, c) in new[] { ("green", t.BarLow), ("amber", t.BarMid), ("red", t.BarHigh), ("peak", t.Peak) })
                Check($"{bar} bars", c, t.Background, 2);
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void The_choices_are_system_then_dark_themes_then_light()
    {
        var choices = BuiltInThemes.Choices.ToList();
        Assert.Equal(BuiltInThemes.System, choices[0]);
        Assert.Equal(17, choices.Count);
        Assert.Equal(choices.Count, choices.Distinct().Count());
        var dark = BuiltInThemes.All.TakeWhile(t => t.Dark).Count();
        Assert.All(BuiltInThemes.All.Skip(dark), t => Assert.False(t.Dark)); // dark first, then light
        Assert.Equal(BuiltInThemes.System, new AppSettings().Theme);
    }

    [Fact]
    public void Unknown_choices_mean_system()
    {
        Assert.Equal("Nord", BuiltInThemes.Normalise("nord"));
        Assert.Equal(BuiltInThemes.System, BuiltInThemes.Normalise("Neon Pink"));
        Assert.Equal(BuiltInThemes.System, BuiltInThemes.Normalise(null));
    }
}
