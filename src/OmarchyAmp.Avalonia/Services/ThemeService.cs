using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Services;

/// <summary>
/// Paints the app in the chosen theme. "System" (the default) is the current Omarchy theme where
/// there is one, followed when it's switched (checked every two seconds: Omarchy swaps the theme
/// folder wholesale, which file watchers miss); elsewhere it's the built-in Dark or Light, as the
/// computer is set (Windows and macOS only say light or dark), followed when that changes.
/// Any other choice is one of <see cref="BuiltInThemes"/>, kept whatever the desktop does.
/// </summary>
public sealed partial class ThemeService(Application app) : IDisposable
{
    private DispatcherTimer? _timer;
    private string? _lastText;
    private bool _watchingPlatform;

    /// <summary>"System" or a built-in theme's name.</summary>
    public string Choice { get; private set; } = BuiltInThemes.System;

    public ThemePalette Palette { get; private set; } = ThemePalette.Default;

    public event Action<ThemePalette>? Changed;

    /// <summary>Whether the computer is set to dark (true), light (false), or doesn't say (null). Replaceable for tests.</summary>
    public Func<bool?> SystemPrefersDark { get; set; } = AskTheSystem;

    /// <summary>The Omarchy theme's colors.toml, or null off Omarchy. Replaceable for tests and the manual's pictures.</summary>
    public Func<string?> ReadOmarchyTheme { get; set; } = ReadThemeText;

    public void Start(string? choice)
    {
        if (OperatingSystem.IsLinux() || ReadThemeText() is not null)
        {
            _timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Poll());
            _timer.Start();
        }
        if (!_watchingPlatform && app.PlatformSettings is { } settings)
        {
            _watchingPlatform = true;
            settings.ColorValuesChanged += (_, _) => { if (Choice == BuiltInThemes.System && _lastText is null) Use(BuiltInThemes.System); };
        }
        Use(choice);
    }

    /// <summary>Switches theme ("System" or a built-in name; anything else means System).</summary>
    public void Use(string? choice)
    {
        Choice = BuiltInThemes.Normalise(choice);
        if (Choice == BuiltInThemes.System) _lastText = ReadOmarchyTheme();
        Apply(Resolve(Choice));
    }

    /// <summary>The colours a choice stands for right now, without using them (the theme picker's swatches).</summary>
    public ThemePalette Resolve(string? choice)
    {
        if (BuiltInThemes.Named(choice) is { } named) return named;
        return ReadOmarchyTheme() is { } text ? ThemePalette.FromColorsToml(text) : SystemPrefersDark() == false ? BuiltInThemes.Light : BuiltInThemes.Dark;
    }

    /// <summary>What "System" means here, for the picker: the Omarchy theme, or light/dark from the computer.</summary>
    public string SystemDescription =>
        ReadOmarchyTheme() is not null ? "Your Omarchy theme, followed when you switch it"
        : $"{(SystemPrefersDark() == false ? "Light" : "Dark")}, as this computer is set";

    private void Poll()
    {
        if (Choice != BuiltInThemes.System) return;
        var text = ReadOmarchyTheme();
        if (text == _lastText) return;
        Use(BuiltInThemes.System);
    }

    private static string? ReadThemeText()
    {
        foreach (var file in ThemePalette.OmarchyThemeFiles())
        {
            try
            {
                if (File.Exists(file)) return File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private void Apply(ThemePalette p)
    {
        Palette = p;
        app.RequestedThemeVariant = p.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var r = app.Resources;
        r["AmpBackground"] = Brush(p.Background);
        r["AmpDarkBackground"] = Brush(p.DarkBackground);
        r["AmpPanel"] = Brush(p.LighterBackground);
        r["AmpForeground"] = Brush(p.Foreground);
        r["AmpDim"] = Brush(p.DimForeground);
        r["AmpBright"] = Brush(p.BrightForeground);
        r["AmpAccent"] = Brush(p.Accent);
        r["AmpSelection"] = Brush(p.Selection);
        r["AmpMuted"] = Brush(p.Muted);
        r["AmpAlarm"] = Brush(p.BarHigh);
        // Fluent's own controls (slider fill, focus rings, menus) pick up the accent too.
        var accent = Color.Parse(p.Accent);
        r["SystemAccentColor"] = accent;
        for (var i = 1; i <= 3; i++)
        {
            r[$"SystemAccentColorLight{i}"] = Color.Parse(BuiltInThemes.Mix(p.Accent, "#ffffff", 0.15 * i));
            r[$"SystemAccentColorDark{i}"] = Color.Parse(BuiltInThemes.Mix(p.Accent, "#000000", 0.15 * i));
        }
        Changed?.Invoke(p);
    }

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    /// <summary>
    /// Windows and macOS say through Avalonia. On Linux it's the desktop portal's color-scheme
    /// (1 dark, 2 light, 0 no preference), then GNOME's setting, then GTK_THEME; otherwise it doesn't say.
    /// </summary>
    private static bool? AskTheSystem()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD())
            return Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant is { } v ? v == PlatformThemeVariant.Dark : null;
        const string Portal = "org.freedesktop.portal.Desktop";
        const string ObjectPath = "/org/freedesktop/portal/desktop";
        static bool? Scheme(string? output) =>
            output is not null && SchemeValue().Match(output) is { Success: true } m
                ? m.Groups[1].Value switch { "1" => true, "2" => false, _ => null }
                : null;
        if (Scheme(Run("gdbus", "call", "--session", "--dest", Portal, "--object-path", ObjectPath, "--method",
                "org.freedesktop.portal.Settings.ReadOne", "org.freedesktop.appearance", "color-scheme")) is { } a) return a;
        if (Scheme(Run("busctl", "--user", "call", Portal, ObjectPath, "org.freedesktop.portal.Settings", "ReadOne", "ss",
                "org.freedesktop.appearance", "color-scheme")) is { } b) return b;
        if (Run("gsettings", "get", "org.gnome.desktop.interface", "color-scheme") is { } g)
        {
            if (g.Contains("prefer-dark", StringComparison.Ordinal)) return true;
            if (g.Contains("prefer-light", StringComparison.Ordinal)) return false;
        }
        if (Environment.GetEnvironmentVariable("GTK_THEME") is { Length: > 0 } gtk)
            return gtk.Contains(":dark", StringComparison.OrdinalIgnoreCase) || gtk.EndsWith("-dark", StringComparison.OrdinalIgnoreCase);
        return null;
    }

    [GeneratedRegex(@"(?:uint32|u)\s+(\d)")]
    private static partial Regex SchemeValue();

    /// <summary>A program's output, or null if it isn't there, fails or takes more than a second and a half.</summary>
    private static string? Run(string program, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(1500))
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
                return null;
            }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public void Dispose() => _timer?.Stop();
}
