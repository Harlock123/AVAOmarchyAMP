using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

/// <summary>
/// Stands in for the yt-dlp program: answers its -J calls with JSON shaped like the real thing
/// (a flat search, a flat playlist, one video's formats), made-up music throughout.
/// </summary>
public sealed class FakeYtDlp
{
    public List<IReadOnlyList<string>> Calls { get; } = [];

    public YtDlp Create() => new(Run);

    public const string PlaylistUrl = "https://www.youtube.com/playlist?list=PLharbour";
    public const string VideoUrl = "https://www.youtube.com/watch?v=nightdrive1";

    private Task<string> Run(IReadOnlyList<string> args, CancellationToken ct)
    {
        Calls.Add(args);
        var target = args[^1];
        if (target.StartsWith("ytsearch", StringComparison.Ordinal)) return Task.FromResult(YouTubeSearch);
        if (target.StartsWith("scsearch", StringComparison.Ordinal)) return Task.FromResult(SoundCloudSearch);
        if (target == PlaylistUrl) return Task.FromResult(Playlist);
        if (target.Contains("watch?v=", StringComparison.Ordinal) && args.Contains("bestaudio/best")) return Task.FromResult(Video);
        throw new YtDlpException(YtDlp.ErrorMessage($"WARNING: something\nERROR: Unsupported URL: {target}\n"));
    }

    private static string Entry(string id, string title, string channel, int seconds, string? live = null) => $$"""
        {"_type": "url", "ie_key": "Youtube", "id": "{{id}}", "url": "https://www.youtube.com/watch?v={{id}}", "title": "{{title}}",
         "uploader": "{{channel}}", "channel": "{{channel}}", "duration": {{(live is null ? seconds.ToString() : "null")}}, "live_status": {{(live is null ? "null" : $"\"{live}\"")}}}
        """;

    private static readonly string YouTubeSearch = $$"""
        {"_type": "playlist", "id": "night drive", "title": "night drive", "extractor_key": "YoutubeSearch", "entries": [
          {{Entry("nightdrive1", "Harbour Lights - Night Drive (Official Audio)", "Harbour Lights", 221)}},
          {{Entry("radio24", "Night Drive Radio - synthwave 24/7", "Neon FM", 0, "is_live")}},
          {"_type": "url", "ie_key": "YoutubeTab", "url": "{{PlaylistUrl}}", "title": "Harbour Lights - Neon Coast (Full Album)", "uploader": "Harbour Lights", "playlist_count": 6},
          {{Entry("tidal03", "Glass Coast - Tidal", "Glass Coast Music", 254)}}
        ]}
        """;

    private static readonly string Playlist = $$"""
        {"_type": "playlist", "id": "PLharbour", "title": "Harbour Lights - Neon Coast (Full Album)", "webpage_url": "{{PlaylistUrl}}", "entries": [
          {{Entry("nightdrive1", "Night Drive", "Harbour Lights", 221)}},
          {{Entry("sodium02", "Sodium Glow", "Harbour Lights", 198)}},
          null,
          {{Entry("lowtide03", "Low Tide", "Harbour Lights", 240)}}
        ]}
        """;

    private const string SoundCloudSearch = """
        {"_type": "playlist", "title": "lofi", "entries": [
          {"_type": "url", "ie_key": "Soundcloud", "url": "https://api.soundcloud.com/tracks/1", "webpage_url": "https://soundcloud.com/marrow/rain-on-glass",
           "title": "Rain on Glass", "uploader": "Marrow", "duration": 183.4},
          {"_type": "url", "ie_key": "SoundcloudSet", "url": "https://soundcloud.com/marrow/sets/quiet-hours", "title": "Quiet Hours", "uploader": "Marrow"}
        ]}
        """;

    private const string Video = """
        {"id": "nightdrive1", "title": "Harbour Lights - Night Drive (Official Audio)", "uploader": "Harbour Lights", "channel": "Harbour Lights",
         "duration": 221, "is_live": false, "extractor_key": "Youtube", "creator": "Harbour Lights", "webpage_url": "https://www.youtube.com/watch?v=nightdrive1",
         "format_id": "251", "ext": "webm", "acodec": "opus", "vcodec": "none", "protocol": "https",
         "url": "https://rr1.googlevideo.example/videoplayback?id=nightdrive1&itag=251",
         "http_headers": {"User-Agent": "Mozilla/5.0 (test)", "Accept-Language": "en-us,en;q=0.5"},
         "formats": [{"format_id": "140", "acodec": "mp4a.40.2"}]}
        """;
}
