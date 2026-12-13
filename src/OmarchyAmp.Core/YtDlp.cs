using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmarchyAmp.Core;

/// <summary>Where the Web tab searches when you type words rather than an address.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WebSite>))]
public enum WebSite { YouTube, SoundCloud }

/// <summary>
/// A page's audio as yt-dlp found it: a direct address ffmpeg can open (with the headers it
/// wants), good for a few hours. Resolve again rather than keeping it.
/// </summary>
public sealed record WebMedia(string StreamUrl, string Title)
{
    public string? Artist { get; init; }
    public TimeSpan? Duration { get; init; }
    public bool IsLive { get; init; }
    /// <summary>"OPUS", "AAC", "MP3"...</summary>
    public string? Codec { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>A search's results or a page's contents: its title, then playlists (as folders) and tracks.</summary>
public sealed record WebListing(string Title, LibraryListing Listing);

/// <summary>yt-dlp failed, or isn't there. The message is meant for the user.</summary>
public sealed class YtDlpException(string message) : IOException(message);

/// <summary>
/// Audio from YouTube, SoundCloud, Bandcamp and the many other sites yt-dlp knows, through the
/// <c>yt-dlp</c> program (as cliamp does). Lists and searches are read flat (one quick call), and
/// a track's audio address is only looked up when it's played, since those addresses expire.
/// </summary>
public sealed class YtDlp
{
    /// <summary>Runs yt-dlp with these arguments and returns what it printed (tests pass a fake).</summary>
    public delegate Task<string> Runner(IReadOnlyList<string> args, CancellationToken ct);

    public const string NotInstalled = "This needs yt-dlp, which isn't installed (or isn't on the PATH).";
    public const int SearchResults = 30;
    private const int MaxListed = 500;

    /// <summary>The yt-dlp on this computer.</summary>
    public static YtDlp Default { get; } = new();

    private readonly Runner? _run;
    private string? _program;

    public YtDlp(Runner? run = null) => _run = run;

    /// <summary>True when yt-dlp can be run (looked for again each time until it's found, so installing it works without a restart).</summary>
    public bool IsAvailable => _run is not null || Program is not null;

    private string? Program => _program ??= Programs.Find("yt-dlp");

    // Sites whose pages are worth handing straight to yt-dlp (anything else is tried only when it turns out to be a web page).
    private static readonly string[] Hosts =
    [
        "youtube.com", "youtu.be", "youtube-nocookie.com", "soundcloud.com", "bandcamp.com", "mixcloud.com", "vimeo.com",
        "bilibili.com", "dailymotion.com", "twitch.tv", "audiomack.com", "nicovideo.jp", "odysee.com",
    ];

    /// <summary>True for a page on a site yt-dlp is for (YouTube, SoundCloud, Bandcamp...), rather than a stream or file.</summary>
    public static bool Handles(string location)
    {
        if (!PlaylistFiles.IsUrl(location) || !Uri.TryCreate(location, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return Hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
    }

    /// <summary>Searches <paramref name="site"/> for words, or lists what an address holds (a video, a playlist, a channel, an album).</summary>
    public async Task<WebListing> ListAsync(string input, WebSite site, CancellationToken ct = default)
    {
        input = input.Trim();
        if (input.Length == 0) throw new YtDlpException("Type something to search for, or paste an address.");
        var isUrl = PlaylistFiles.IsUrl(input);
        var target = isUrl ? input : $"{(site == WebSite.SoundCloud ? "scsearch" : "ytsearch")}{SearchResults}:{input}";
        var json = await RunAsync(["-J", "--flat-playlist", "--playlist-end", MaxListed.ToString(CultureInfo.InvariantCulture), "--no-warnings", target], ct);
        var listing = ParseListing(json);
        return isUrl ? listing : listing with { Title = $"“{input}” on {SiteName(site)}" };
    }

    /// <summary>The audio behind a page, ready to play now.</summary>
    public async Task<WebMedia> ResolveAsync(string url, CancellationToken ct = default)
    {
        var json = await RunAsync(["-J", "-f", "bestaudio/best", "--no-playlist", "--no-warnings", url], ct);
        return ParseMedia(json);
    }

    /// <summary>
    /// Saves a page's best audio into <paramref name="folder"/> as it comes (no converting), and
    /// says where it went and its codec ("opus", "mp4a.40.2"...). <paramref name="progress"/> gets 0 to 1.
    /// </summary>
    public async Task<(string File, string? Codec)> DownloadAsync(string url, string folder, Action<double>? progress = null, CancellationToken ct = default)
    {
        string[] args =
        [
            "-f", "bestaudio/best", "--no-playlist", "--no-warnings", "--newline", "--progress",
            "--progress-template", "download:[progress] %(progress._percent_str)s",
            "-o", Path.Combine(folder, "%(id)s.%(ext)s"),
            "--print", "after_move:[file] %(filepath)s", "--print", "after_move:[codec] %(acodec)s",
            url,
        ];
        string? file = null, codec = null;
        void Line(string line)
        {
            line = line.Trim();
            if (line.StartsWith("[progress]", StringComparison.Ordinal))
            {
                var number = line["[progress]".Length..].Trim().TrimEnd('%');
                if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)) progress?.Invoke(Math.Clamp(percent / 100, 0, 1));
            }
            else if (line.StartsWith("[file] ", StringComparison.Ordinal)) file = line[7..].Trim();
            else if (line.StartsWith("[codec] ", StringComparison.Ordinal)) codec = line[8..].Trim() is { Length: > 0 } c && c != "NA" && c != "none" ? c : null;
        }
        if (_run is not null)
            foreach (var line in (await _run(args, ct)).Split('\n')) Line(line);
        else await RunLinesAsync(args, Line, TimeSpan.FromMinutes(30), ct);
        if (file is null || !File.Exists(file)) throw new YtDlpException("yt-dlp didn't save the audio.");
        return (file, codec);
    }

    public static string SiteName(WebSite site) => site == WebSite.SoundCloud ? "SoundCloud" : "YouTube";

    // ---- Reading yt-dlp's JSON ----------------------------------------------------------------

    internal static WebListing ParseListing(string json)
    {
        var root = Parse(json);
        if (Str(root["_type"]) is not "playlist")
        {
            // One video or track.
            var single = TrackFrom(root) ?? throw new YtDlpException("yt-dlp found nothing to play there.");
            return new WebListing(single.Title, new LibraryListing([], [single]));
        }

        var folders = new List<LibraryFolder>();
        var tracks = new List<StationTrack>();
        foreach (var entry in (root["entries"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (IsList(entry))
            {
                var url = Str(entry["webpage_url"]) ?? Str(entry["url"]);
                if (url is null) continue;
                var count = Num(entry["playlist_count"]) is { } n ? MusicLibrary.Count((int)n, "item") : null;
                folders.Add(new LibraryFolder(LibraryFolderKind.Playlist, url, Str(entry["title"]) ?? url,
                    MusicLibrary.Join(Str(entry["uploader"]) ?? Str(entry["channel"]), count)));
            }
            else if (TrackFrom(entry) is { } track) tracks.Add(track);
        }
        var title = Str(root["title"]) ?? Str(root["webpage_url"]) ?? "yt-dlp";
        return new WebListing(title, new LibraryListing(folders, tracks));
    }

    /// <summary>An entry that is itself a list: a playlist, an album, a channel's tab.</summary>
    private static bool IsList(JsonObject entry)
    {
        if (Str(entry["_type"]) == "playlist") return true;
        var ie = Str(entry["ie_key"]) ?? "";
        if (ie.EndsWith("Tab", StringComparison.Ordinal) || ie.EndsWith("Playlist", StringComparison.Ordinal) || ie.EndsWith("Set", StringComparison.Ordinal)
            || ie.EndsWith("Album", StringComparison.Ordinal) || ie.EndsWith("User", StringComparison.Ordinal))
            return true;
        var url = Str(entry["url"]) ?? "";
        return url.Contains("/playlist?", StringComparison.Ordinal) || url.Contains("/sets/", StringComparison.Ordinal) || url.Contains("/album/", StringComparison.Ordinal);
    }

    private static StationTrack? TrackFrom(JsonObject e)
    {
        var url = Str(e["webpage_url"]) ?? Str(e["original_url"]) ?? Str(e["url"]);
        if (url is null || !PlaylistFiles.IsUrl(url)) return null;
        var title = Str(e["track"]) ?? Str(e["title"]) ?? url;
        var uploader = Str(e["uploader"]) ?? Str(e["channel"]);
        var youTube = (Str(e["ie_key"]) ?? Str(e["extractor_key"]) ?? "").StartsWith("Youtube", StringComparison.Ordinal);
        // A YouTube uploader is a channel, rarely the artist, so it goes on the details line instead of the title.
        var artist = Str(e["artist"]) ?? (youTube ? null : Str(e["creator"]) ?? uploader);
        var album = Str(e["album"]) ?? (artist is null ? uploader : null);
        var live = e["is_live"]?.GetValueKind() == JsonValueKind.True || Str(e["live_status"]) == "is_live";
        return new StationTrack(title, artist, album, url, 0)
        {
            Duration = !live && Num(e["duration"]) is { } s && s > 0 ? TimeSpan.FromSeconds(s) : null,
            Format = live ? "live" : null,
        };
    }

    internal static WebMedia ParseMedia(string json)
    {
        var root = Parse(json);
        // An album or playlist despite --no-playlist: its first track.
        if (Str(root["_type"]) == "playlist")
            root = (root["entries"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault()
                   ?? throw new YtDlpException("That list is empty.");

        // A format yt-dlp would merge (video + audio) lists its parts; take the audio one.
        var format = (root["requested_formats"] as JsonArray ?? []).OfType<JsonObject>()
                         .FirstOrDefault(f => Str(f["acodec"]) is { } a && a != "none")
                     ?? root;
        var stream = Str(format["url"]) ?? Str(root["url"]) ?? throw new YtDlpException("yt-dlp found no audio there.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if ((format["http_headers"] ?? root["http_headers"]) is JsonObject h)
            foreach (var (key, value) in h)
                if (Str(value) is { } v) headers[key] = v;

        var live = root["is_live"]?.GetValueKind() == JsonValueKind.True || Str(root["live_status"]) == "is_live";
        var youTube = (Str(root["extractor_key"]) ?? "").StartsWith("Youtube", StringComparison.Ordinal);
        var title = Str(root["track"]) ?? Str(root["title"]) ?? stream;
        // yt-dlp stamps a live stream's title with the time it was asked ("... 2026-12-13 00:17").
        if (live) title = Regex.Replace(title, @"\s+\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", "");
        return new WebMedia(stream, title)
        {
            Artist = Str(root["artist"]) ?? (youTube ? null : Str(root["creator"]) ?? Str(root["uploader"]) ?? Str(root["channel"])),
            Duration = !live && Num(root["duration"]) is { } s && s > 0 ? TimeSpan.FromSeconds(s) : null,
            IsLive = live,
            Codec = CodecName(Str(format["acodec"]), Str(format["ext"]) ?? Str(root["ext"])),
            Headers = headers,
        };
    }

    private static string? CodecName(string? acodec, string? ext)
    {
        var codec = acodec?.Split('.')[0].ToLowerInvariant();
        return codec switch
        {
            null or "none" or "" => ext?.ToUpperInvariant(),
            "mp4a" or "aac" => "AAC",
            "mp3" => "MP3",
            "opus" => "OPUS",
            "vorbis" => "OGG",
            "flac" => "FLAC",
            _ => codec.Length <= 5 ? codec.ToUpperInvariant() : ext?.ToUpperInvariant(),
        };
    }

    private static JsonObject Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? throw new YtDlpException("yt-dlp gave an answer this app can't read.");
        }
        catch (JsonException)
        {
            throw new YtDlpException("yt-dlp gave an answer this app can't read.");
        }
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s ? s : null;

    private static double? Num(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v.GetValue<double>() : null;

    // ---- Running it -------------------------------------------------------------------------

    private async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (_run is not null) return await _run(args, ct);
        var program = Program ?? throw new YtDlpException(NotInstalled);
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new YtDlpException("yt-dlp didn't start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new YtDlpException($"yt-dlp didn't start: {ex.Message}");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                var text = await output;
                // A list with an unavailable video in it still prints the rest, with a failing exit code.
                if (process.ExitCode == 0 || text.TrimStart().StartsWith('{')) return text;
                throw new YtDlpException(ErrorMessage(await errors));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
                throw new YtDlpException("yt-dlp took too long to answer.");
            }
        }
    }

    /// <summary>Runs yt-dlp, handing each line it prints to <paramref name="line"/> as it comes (for long jobs with progress).</summary>
    private async Task RunLinesAsync(IReadOnlyList<string> args, Action<string> line, TimeSpan limit, CancellationToken ct)
    {
        var program = Program ?? throw new YtDlpException(NotInstalled);
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new YtDlpException("yt-dlp didn't start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new YtDlpException($"yt-dlp didn't start: {ex.Message}");
        }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } text) line(text);
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0) throw new YtDlpException(ErrorMessage(await errors));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
                throw new YtDlpException("yt-dlp took too long.");
            }
        }
    }

    /// <summary>yt-dlp's last "ERROR: [site] id: why", as just the why.</summary>
    internal static string ErrorMessage(string stderr)
    {
        var line = stderr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal));
        if (line is null) return "yt-dlp couldn't read that.";
        line = line["ERROR:".Length..].Trim();
        line = Regex.Replace(line, @"^\[[^\]]+\]\s*(\S+:\s+)?", "");
        return line.Length > 0 ? line : "yt-dlp couldn't read that.";
    }
}
