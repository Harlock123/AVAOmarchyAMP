using System.Globalization;

namespace OmarchyAmp.Core;

/// <summary>
/// The themes to pick from when not following the system: the same sixteen palettes as AVAERD and
/// AVASyntheticPatients (dark ones first, then light), mapped onto the player's colours.
/// "System" follows the desktop: the Omarchy theme on Omarchy, otherwise Dark or Light as the
/// computer is set (Windows and macOS only expose light or dark).
/// </summary>
public static class BuiltInThemes
{
    public const string System = "System";

    public static ThemePalette Dark { get; } = Make("Dark", true, "#14161B", "#1B1E25", "#101217", "#1A1D24", "#2D323D", "#DDE1E8", "#7D8594", "#7FD1C7", "#F2D18B", "#8FD694", "#FF7A7A", band: "#1E3A34");
    public static ThemePalette Light { get; } = Make("Light", false, "#F6F7F9", "#ECEEF2", "#FFFFFF", "#FFFFFF", "#CDD2DB", "#1D2330", "#5F6778", "#0F7F74", "#8A5C00", "#2E7D32", "#C62828");

    //                                                   Window     Bar        Sheet      Card       Border     Text       Dim        Accent     Value      Good       Error
    public static IReadOnlyList<ThemePalette> All { get; } =
    [
        Dark,
        Make("Nord", true,                "#2E3440", "#3B4252", "#272C36", "#353C4A", "#4C566A", "#ECEFF4", "#9AA3B5", "#88C0D0", "#EBCB8B", "#A3BE8C", "#E07A84"),
        Make("Dracula", true,             "#282A36", "#21222C", "#1E1F29", "#2F3142", "#44475A", "#F8F8F2", "#959CC7", "#8BE9FD", "#F1FA8C", "#50FA7B", "#FF5555"),
        Make("Solarized Dark", true,      "#002B36", "#073642", "#00212B", "#06323D", "#1F4E5A", "#C4CFCF", "#7D9399", "#2AA198", "#B58900", "#859900", "#E55B58"),
        Make("Monokai", true,             "#272822", "#1E1F1C", "#1B1C18", "#31322B", "#49483E", "#F8F8F2", "#A0A08C", "#66D9EF", "#E6DB74", "#A6E22E", "#F92672"),
        Make("Gruvbox Dark", true,        "#282828", "#32302F", "#1D2021", "#3C3836", "#504945", "#EBDBB2", "#A89984", "#8EC07C", "#FABD2F", "#B8BB26", "#FB4934"),
        Make("One Dark", true,            "#282C34", "#21252B", "#1E2127", "#2C313A", "#3E4451", "#C8CDD5", "#8A909A", "#56B6C2", "#E5C07B", "#98C379", "#E06C75"),
        Make("Tokyo Night", true,         "#1A1B26", "#16161E", "#13131A", "#1F2335", "#292E42", "#C0CAF5", "#7F87B0", "#7DCFFF", "#E0AF68", "#9ECE6A", "#F7768E"),
        Make("Catppuccin Mocha", true,    "#1E1E2E", "#181825", "#11111B", "#252536", "#45475A", "#CDD6F4", "#9399B2", "#94E2D5", "#F9E2AF", "#A6E3A1", "#F38BA8"),
        Make("High Contrast Dark", true,  "#000000", "#0A0A0A", "#000000", "#101010", "#9A9A9A", "#FFFFFF", "#D6D6D6", "#00FFFF", "#FFFF00", "#4CFF4C", "#FF6B6B", band: "#003A3A"),
        Light,
        Make("Solarized Light", false,    "#FDF6E3", "#EEE8D5", "#FFFBEF", "#FFFCF3", "#D6CFB8", "#2F3D42", "#5D6E73", "#1B7D76", "#7D5F00", "#5A6B00", "#BE2A27"),
        Make("Gruvbox Light", false,      "#FBF1C7", "#F2E5BC", "#F9F5D7", "#FDF7DC", "#D5C4A1", "#3C3836", "#6C6058", "#3D7352", "#8F5D0A", "#5F5B0A", "#9D0006"),
        Make("Catppuccin Latte", false,   "#EFF1F5", "#E6E9EF", "#FFFFFF", "#F8F9FB", "#CCD0DA", "#3A3D54", "#5E6178", "#137C80", "#8A5E04", "#2E7A1E", "#C80E36"),
        Make("Sepia", false,              "#F4ECD8", "#EADFC6", "#FBF5E6", "#FBF6EA", "#D2C3A0", "#3E3222", "#685A45", "#2D6E66", "#7E5300", "#4C6B1F", "#A52A2A"),
        Make("High Contrast Light", false, "#FFFFFF", "#F0F0F0", "#FFFFFF", "#FFFFFF", "#5A5A5A", "#000000", "#2E2E2E", "#005A7A", "#5E4500", "#145A14", "#A80000", band: "#CDEBF5"),
    ];

    /// <summary>"System", then every theme: the order the theme menu lists them.</summary>
    public static IEnumerable<string> Choices => new[] { System }.Concat(All.Select(t => t.Name));

    public static ThemePalette? Named(string? name) => All.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A known choice's proper spelling, or "System" for anything else (an old or mistyped setting).</summary>
    public static string Normalise(string? choice) => Named(choice)?.Name ?? System;

    /// <summary>
    /// Maps a palette onto the player: the window, panels (sheet), buttons (card on dark, bar on light),
    /// text, the accent, and the visualizer's green / amber / red from good / value / error.
    /// </summary>
    private static ThemePalette Make(string name, bool dark, string window, string bar, string sheet, string card, string border,
        string text, string dim, string accent, string value, string good, string error, string? band = null) => new()
    {
        Name = name,
        Dark = dark,
        Background = window.ToLowerInvariant(),
        DarkBackground = sheet.ToLowerInvariant(),
        LighterBackground = (dark ? card : bar).ToLowerInvariant(),
        Foreground = text.ToLowerInvariant(),
        BrightForeground = Mix(text, dark ? "#FFFFFF" : "#000000", 0.3),
        DimForeground = dim.ToLowerInvariant(),
        Accent = accent.ToLowerInvariant(),
        Selection = band?.ToLowerInvariant() ?? Mix(accent, window, dark ? 0.8 : 0.85),
        Muted = border.ToLowerInvariant(),
        BarLow = good.ToLowerInvariant(),
        BarMid = value.ToLowerInvariant(),
        BarHigh = error.ToLowerInvariant(),
        Peak = text.ToLowerInvariant(),
    };

    /// <summary><paramref name="share"/> of the way from colour <paramref name="a"/> to <paramref name="b"/>.</summary>
    public static string Mix(string a, string b, double share)
    {
        var (x, y) = (Rgb(a), Rgb(b));
        int C(int i) => (int)Math.Round(x[i] + (y[i] - x[i]) * share);
        return $"#{C(0):x2}{C(1):x2}{C(2):x2}";
    }

    /// <summary>WCAG contrast ratio between two colours: 1 (none) to 21 (black on white).</summary>
    public static double Contrast(string a, string b)
    {
        static double L(string c)
        {
            var v = Rgb(c);
            static double Ch(int b) => b / 255.0 is var s && s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            return 0.2126 * Ch(v[0]) + 0.7152 * Ch(v[1]) + 0.0722 * Ch(v[2]);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static int[] Rgb(string hex)
    {
        var h = hex.TrimStart('#');
        return [int.Parse(h[..2], NumberStyles.HexNumber), int.Parse(h[2..4], NumberStyles.HexNumber), int.Parse(h[4..6], NumberStyles.HexNumber)];
    }
}
