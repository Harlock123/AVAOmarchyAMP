using System.Diagnostics;
using System.Text.Json;

namespace OmarchyAmp.Core;

/// <summary>What the player remembers between runs, kept as JSON in the user's config folder.</summary>
public sealed record AppSettings
{
    public double Volume { get; init; } = 0.8;
    public bool Mono { get; init; }
    /// <summary>Playback speed, 0.25 to 2 (pitch kept).</summary>
    public double Speed { get; init; } = 1;
    /// <summary>The output the sound goes to, by its full name; null for the system's default. Not used on macOS.</summary>
    public string? OutputDevice { get; init; }
    public string Visualizer { get; init; } = "Bars";
    /// <summary>"System" (the Omarchy theme, or light/dark as the computer is set) or a built-in theme's name.</summary>
    public string Theme { get; init; } = BuiltInThemes.System;
    public bool EqualizerVisible { get; init; }
    /// <summary>The tab open last time: 0 playlist, 1 radio, 2 library, 3 web.</summary>
    public int Tab { get; init; }
    public EqualizerSettings Equalizer { get; init; } = EqualizerSettings.Flat;
    /// <summary>Stations the user added or saved from a search.</summary>
    public IReadOnlyList<RadioStation> MyStations { get; init; } = [];
    /// <summary>The Radio tab makes no secure connections: plain HTTP searches, and only stations that need no SSL.</summary>
    public bool RadioWithoutSsl { get; init; }
    /// <summary>Signed-in Navidrome, Jellyfin and Plex servers (tokens, never passwords).</summary>
    public IReadOnlyList<MediaServer> MediaServers { get; init; } = [];
    /// <summary>The server the Library tab showed last.</summary>
    public string? LibraryServer { get; init; }
    /// <summary>Where downloaded tracks go; null for ~/Music/AVAOmarchyAMP.</summary>
    public string? DownloadFolder { get; init; }
    /// <summary>Where the Web tab searches.</summary>
    public WebSite WebSite { get; init; }
    /// <summary>Plugins turned on (with what was approved) or off, and their settings.</summary>
    public IReadOnlyList<Plugins.PluginSetting> Plugins { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>~/.config/AVAOmarchyAMP/settings.json on Linux and macOS, %APPDATA%\AVAOmarchyAMP on Windows.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "AVAOmarchyAMP", "settings.json");

    /// <summary>The saved settings, or the defaults when there are none or they can't be read.</summary>
    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
            return settings with
            {
                Equalizer = (settings.Equalizer ?? EqualizerSettings.Flat).Clamped(),
                MyStations = (settings.MyStations ?? []).Where(s => s is not null && PlaylistFiles.IsUrl(s.Url ?? "")).ToList(),
                MediaServers = (settings.MediaServers ?? []).Where(s => s is not null && MediaServer.NormaliseUrl(s.Url) is not null).ToList(),
                Plugins = (settings.Plugins ?? []).Where(p => p is not null && !string.IsNullOrEmpty(p.Id)).Select(p => p with { Config = p.Config ?? new Dictionary<string, string>() }).ToList(),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Trace.WriteLine($"Settings unreadable, using defaults: {ex.Message}");
            return new AppSettings();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, overwrite: true); // never leave a half-written file behind
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Could not save settings: {ex.Message}");
        }
    }
}
