using System.Globalization;

namespace OmarchyAmp.Core;

/// <summary>
/// The colours the player is drawn in, as "#rrggbb" strings. On an Omarchy desktop they come from
/// the current theme's <c>colors.toml</c> and follow theme changes; elsewhere the default below
/// (Tokyo Night, Omarchy's first theme) is used.
/// </summary>
public sealed record ThemePalette
{
    /// <summary>"Omarchy" for the desktop's own theme, otherwise a built-in theme's name.</summary>
    public string Name { get; init; } = "Tokyo Night";
    public bool Dark { get; init; } = true;
    public string Background { get; init; } = "#1a1b26";
    public string DarkBackground { get; init; } = "#13141c";
    public string LighterBackground { get; init; } = "#24283b";
    public string Foreground { get; init; } = "#a9b1d6";
    public string DimForeground { get; init; } = "#7f87b0";
    public string BrightForeground { get; init; } = "#c0caf5";
    public string Accent { get; init; } = "#7aa2f7";
    public string Selection { get; init; } = "#292e42";
    public string Muted { get; init; } = "#414868";
    /// <summary>The visualizer's gradient, bottom to top, and its peak caps.</summary>
    public string BarLow { get; init; } = "#9ece6a";
    public string BarMid { get; init; } = "#e0af68";
    public string BarHigh { get; init; } = "#f7768e";
    public string Peak { get; init; } = "#c0caf5";

    public static ThemePalette Default { get; } = new();

    /// <summary>Where Omarchy keeps the current theme's colours (newer and older layouts).</summary>
    public static IEnumerable<string> OmarchyThemeFiles()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } s ? s : Path.Combine(home, ".local", "state");
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(home, ".config");
        yield return Path.Combine(state, "omarchy", "current", "theme", "colors.toml");
        yield return Path.Combine(config, "omarchy", "current", "theme", "colors.toml");
    }

    /// <summary>The current Omarchy theme, or null when there is none (not Omarchy, or unreadable).</summary>
    public static ThemePalette? LoadOmarchy()
    {
        foreach (var file in OmarchyThemeFiles())
        {
            try
            {
                if (File.Exists(file)) return FromColorsToml(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>
    /// Reads Omarchy's <c>colors.toml</c>: flat <c>key = "value"</c> lines. Missing keys keep the
    /// defaults, so partial or older themes still work.
    /// </summary>
    public static ThemePalette FromColorsToml(string toml)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or '[') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            var hash = value.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0 && !value.StartsWith('"')) value = value[..hash].Trim();
            values[key] = value.Trim('"', '\'');
        }

        var d = Default;
        string Pick(string fallback, params string[] keys)
        {
            foreach (var key in keys)
                if (values.TryGetValue(key, out var v) && IsColour(v)) return Normalise(v);
            return fallback;
        }

        return new ThemePalette
        {
            Name = "Omarchy",
            Dark = !values.TryGetValue("mode", out var mode) || !mode.Equals("light", StringComparison.OrdinalIgnoreCase),
            Background = Pick(d.Background, "background"),
            DarkBackground = Pick(d.DarkBackground, "dark_background", "background"),
            LighterBackground = Pick(d.LighterBackground, "lighter_background", "selection"),
            Foreground = Pick(d.Foreground, "foreground"),
            DimForeground = Pick(d.DimForeground, "dark_foreground", "muted"),
            BrightForeground = Pick(d.BrightForeground, "bright_foreground", "foreground"),
            Accent = Pick(d.Accent, "accent", "blue"),
            Selection = Pick(d.Selection, "selection", "lighter_background"),
            Muted = Pick(d.Muted, "muted", "dark_foreground"),
            BarLow = Pick(d.BarLow, "green"),
            BarMid = Pick(d.BarMid, "yellow"),
            BarHigh = Pick(d.BarHigh, "red"),
            Peak = Pick(d.Peak, "bright_foreground", "foreground"),
        };
    }

    private static bool IsColour(string v)
    {
        var hex = v.TrimStart('#');
        return v.StartsWith('#') && hex.Length is 3 or 6 or 8 && int.TryParse(hex.Length == 8 ? hex[2..] : hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
    }

    private static string Normalise(string v)
    {
        var hex = v.TrimStart('#');
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
        return "#" + hex.ToLowerInvariant();
    }
}
