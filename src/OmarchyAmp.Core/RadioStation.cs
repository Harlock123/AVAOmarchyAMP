namespace OmarchyAmp.Core;

/// <summary>Where a station in the list came from.</summary>
public enum StationSource { Cliamp, Omarchy, Custom, RadioBrowser }

/// <summary>An internet radio station (or any HTTP stream worth keeping).</summary>
public sealed record RadioStation(string Name, string Url, string Genre = "", string Description = "", StationSource Source = StationSource.Custom, string? TracksUrl = null)
{
    /// <summary>True when the station publishes the list of songs it plays (cliamp's stations do).</summary>
    public bool HasTracks => TracksUrl is not null;

    /// <summary>True when its stream is an https address.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsSsl => Url.StartsWith("https:", StringComparison.OrdinalIgnoreCase);

    /// <summary>cliamp's station at <c>.../&lt;id&gt;/stream</c> lists its songs at <c>.../&lt;id&gt;/tracks</c>.</summary>
    public static string? CliampTracksUrl(string streamUrl) =>
        streamUrl.StartsWith("https://radio.cliamp.stream/", StringComparison.OrdinalIgnoreCase) && streamUrl.EndsWith("/stream", StringComparison.Ordinal)
            ? streamUrl[..^"stream".Length] + "tracks"
            : null;

    public string SourceLabel => Source switch
    {
        StationSource.Cliamp => "cliamp",
        StationSource.Omarchy => "Omarchy",
        StationSource.RadioBrowser => "online",
        _ => "mine",
    };

    /// <summary>
    /// cliamp's own stations (radio.cliamp.stream), as its radio provider lists them. cliamp fetches
    /// the live list from https://radio.cliamp.stream/stations; this copy is the offline fallback.
    /// </summary>
    public static IReadOnlyList<RadioStation> CliampStations { get; } = BuiltInCliamp().Select(s => s with { TracksUrl = CliampTracksUrl(s.Url) }).ToList();

    private static RadioStation[] BuiltInCliamp() =>
    [
        new("Lofi", "https://radio.cliamp.stream/lofi/stream", "Lofi", "Lofi 24/7 with StreamBeats", StationSource.Cliamp),
        new("Meditative", "https://radio.cliamp.stream/meditative/stream", "Meditative Ambient", "Calm ambient instrumentals for focus and rest", StationSource.Cliamp),
        new("Synthwave", "https://radio.cliamp.stream/synthwave/stream", "Synthwave", "Synthwave 24/7 with StreamBeats", StationSource.Cliamp),
        new("EDM", "https://radio.cliamp.stream/edm/stream", "EDM", "EDM 24/7 with StreamBeats", StationSource.Cliamp),
        new("Omarchy", "https://radio.cliamp.stream/omarchy/stream", "Electronic", "Songs about Omarchy by Ryan R. Hughes", StationSource.Cliamp),
        new("Chiptunes", "https://radio.cliamp.stream/chiptune/stream", "Chiptune", "8-bit and tracker music, all Creative Commons", StationSource.Cliamp),
        new("Amiga", "https://radio.cliamp.stream/amiga/stream", "Amiga", "Amiga tracker modules from the demoscene", StationSource.Cliamp),
        new("NCS", "https://radio.cliamp.stream/ncs/stream", "Electronic", "NoCopyrightSounds 24/7", StationSource.Cliamp),
        new("NCS House", "https://radio.cliamp.stream/ncs-house/stream", "House", "NoCopyrightSounds - House 24/7", StationSource.Cliamp),
        new("NCS Dubstep", "https://radio.cliamp.stream/ncs-dubstep/stream", "Dubstep", "NoCopyrightSounds - Dubstep 24/7", StationSource.Cliamp),
        new("NCS Drum & Bass", "https://radio.cliamp.stream/ncs-dnb/stream", "Drum & Bass", "NoCopyrightSounds - Drum & Bass 24/7", StationSource.Cliamp),
        new("NCS Trap", "https://radio.cliamp.stream/ncs-trap/stream", "Trap", "NoCopyrightSounds - Trap 24/7", StationSource.Cliamp),
        new("NCS Phonk", "https://radio.cliamp.stream/ncs-phonk/stream", "Phonk", "NoCopyrightSounds - Phonk 24/7", StationSource.Cliamp),
        new("NCS Pop", "https://radio.cliamp.stream/ncs-pop/stream", "Pop", "NoCopyrightSounds - Pop 24/7", StationSource.Cliamp),
        new("NCS Chill", "https://radio.cliamp.stream/ncs-chill/stream", "Chill", "NoCopyrightSounds - Chill 24/7", StationSource.Cliamp),
    ];

    /// <summary>
    /// Omarchy's addition to cliamp's defaults (/usr/share/omarchy/config/cliamp/config.toml): the
    /// Omarchy anthem from Omarchy Radio, which cliamp plays the first time it opens.
    /// </summary>
    public static RadioStation OmarchyAnthem { get; } = new(
        "Omarchy Anthem", "https://radio.omarchy.org/tracks/kevin-koontz-we-can-fix-everything-the-ultimate-machine.mp3",
        "Omarchy Radio", "Kevin Koontz - We Can Fix Everything (The Ultimate Machine)", StationSource.Omarchy);
}
