using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmarchyAmp.Core;

/// <summary>A track to download: where from, and what it is (for its file name and tags).</summary>
public sealed record DownloadRequest(string Url, string Title)
{
    public string? Artist { get; init; }
    /// <summary>The album; for a page from YouTube and the like, the channel.</summary>
    public string? Album { get; init; }
    public int? Number { get; init; }
    /// <summary>"flac", "mp3"... when the source says.</summary>
    public string? Format { get; init; }
    public TimeSpan? Duration { get; init; }
}

public enum DownloadState { Waiting, Downloading, Done, Failed }

/// <summary>One download, as it goes. <see cref="Downloader.Changed"/> is raised (on a worker thread) as it moves on.</summary>
public sealed class DownloadJob(DownloadRequest request, string? folder = null)
{
    public DownloadRequest Request { get; } = request;
    /// <summary>The folder picked for this download alone; null for the downloads folder.</summary>
    public string? Folder { get; } = folder;
    public DownloadState State { get; internal set; }
    /// <summary>0 to 1; negative while the size isn't known.</summary>
    public double Progress { get; internal set; }
    /// <summary>The saved file, when done.</summary>
    public string? File { get; internal set; }
    /// <summary>Why it failed, for the user.</summary>
    public string? Error { get; internal set; }
}

/// <summary>A download that can't be done, with a message for the user.</summary>
public sealed class DownloadException(string message) : IOException(message);

/// <summary>A downloaded track, as the downloads folder's index remembers it.</summary>
public sealed record DownloadedTrack(string Key, string File, string Title, string Artist, string? Album, int? Number, double? Seconds);

/// <summary>
/// Saves tracks into a folder on this computer so they play without the internet: files on a music
/// server or a station's song list exactly as they are, and pages from YouTube, SoundCloud and the
/// like through yt-dlp (its best audio, unconverted, then tagged by ffmpeg). Files are named
/// <c>Artist/Album/NN Artist - Title.ext</c>. The folder's index (<see cref="IndexName"/>) remembers which
/// source each file came from, keyed without sign-in tokens, so <see cref="LocalCopy"/> can play
/// the saved file instead of the address. Two downloads run at a time.
/// </summary>
public sealed class Downloader : IDisposable
{
    /// <summary>Runs a program (ffmpeg) and returns its exit code. Tests pass a fake.</summary>
    public delegate Task<int> ToolRunner(string program, IReadOnlyList<string> args, CancellationToken ct);

    public const string IndexName = ".avaomarchyamp-downloads.json";
    private const string TempFolder = ".downloading";
    private const long MaxBytes = 2L << 30;

    private readonly HttpClient _http;
    private readonly YtDlp _ytDlp;
    private readonly ToolRunner? _ffmpeg;
    private readonly bool _fakeFfmpeg;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<DownloadJob> _jobs = [];
    private readonly Lock _lock = new();
    private Dictionary<string, DownloadedTrack> _index = [];

    public Downloader(string folder, HttpClient http, YtDlp ytDlp, ToolRunner? ffmpeg = null, int parallel = 2)
    {
        _http = http;
        _ytDlp = ytDlp;
        _ffmpeg = ffmpeg;
        _fakeFfmpeg = ffmpeg is not null;
        _slots = new SemaphoreSlim(Math.Max(1, parallel));
        Folder = folder;
    }

    /// <summary>~/Music/AVAOmarchyAMP (the system's Music folder where it has one).</summary>
    public static string DefaultFolder
    {
        get
        {
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrEmpty(music)) music = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music");
            return Path.Combine(music, "AVAOmarchyAMP");
        }
    }

    /// <summary>Where downloads go. Changing it doesn't move what's there; the new folder's own index is read.</summary>
    public string Folder
    {
        get;
        set
        {
            var full = Path.GetFullPath(string.IsNullOrWhiteSpace(value) ? DefaultFolder : value.Trim());
            lock (_lock)
            {
                field = full;
                _index = ReadIndex(full).ToDictionary(t => t.Key);
            }
            // Half-finished downloads from an earlier run are useless (a day old, so never one in progress).
            try
            {
                var temp = new DirectoryInfo(Path.Combine(full, TempFolder));
                if (temp.Exists)
                    foreach (var dir in temp.EnumerateDirectories().Where(d => d.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)))
                        dir.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    } = "";

    /// <summary>A download changed state or progress. Raised on a worker thread.</summary>
    public event Action<DownloadJob>? Changed;

    public IReadOnlyList<DownloadJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    /// <summary>The downloaded file for a source address, if there is one and it's still there.</summary>
    public string? LocalCopy(string url)
    {
        if (!PlaylistFiles.IsUrl(url)) return null;
        lock (_lock)
        {
            if (!_index.TryGetValue(Key(url), out var track)) return null;
            var path = Path.Combine(Folder, track.File.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>The file a source address was saved to in a folder (null: the downloads folder), if it's still there.</summary>
    public string? LocalCopy(string url, string? folder)
    {
        if (OtherFolder(folder) is not { } other) return LocalCopy(url);
        if (!PlaylistFiles.IsUrl(url)) return null;
        var key = Key(url);
        return ReadIndex(other).FirstOrDefault(t => t.Key == key) is { } track
            && Path.Combine(other, track.File.Replace('/', Path.DirectorySeparatorChar)) is var path && File.Exists(path) ? path : null;
    }

    /// <summary>The full path of a folder that isn't the downloads folder; null if it is, or none was given.</summary>
    private string? OtherFolder(string? folder) =>
        string.IsNullOrWhiteSpace(folder) || Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) is var full && full == Path.TrimEndingDirectorySeparator(Folder) ? null : full;

    /// <summary>
    /// Queues a download, into <paramref name="folder"/> or else the downloads folder; a track already
    /// saved there (or on its way) isn't fetched again.
    /// </summary>
    public DownloadJob Add(DownloadRequest request, string? folder = null)
    {
        var key = Key(request.Url);
        folder = OtherFolder(folder);
        DownloadJob job;
        lock (_lock)
        {
            var running = _jobs.FirstOrDefault(j => j.State is DownloadState.Waiting or DownloadState.Downloading && j.Folder == folder && Key(j.Request.Url) == key);
            if (running is not null) return running;
            job = new DownloadJob(request, folder);
            _jobs.Add(job);
            if (_jobs.Count > 500) _jobs.RemoveAll(j => j.State is DownloadState.Done or DownloadState.Failed && _jobs.IndexOf(j) < _jobs.Count - 500);
        }
        if (LocalCopy(request.Url, folder) is { } existing)
        {
            job.State = DownloadState.Done;
            job.File = existing;
            job.Progress = 1;
            Changed?.Invoke(job);
            return job;
        }
        Changed?.Invoke(job);
        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    private async Task RunAsync(DownloadJob job)
    {
        var ct = _stop.Token;
        string? temp = null;
        try
        {
            await _slots.WaitAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        try
        {
            job.State = DownloadState.Downloading;
            job.Progress = -1;
            Changed?.Invoke(job);
            var folder = job.Folder ?? Folder;
            string tempDir;
            lock (_lock) tempDir = Directory.CreateDirectory(Path.Combine(folder, TempFolder, Guid.NewGuid().ToString("N")[..12])).FullName;
            temp = tempDir;
            var request = job.Request;
            var progress = (double p) => { job.Progress = p; Changed?.Invoke(job); };

            string file, ext;
            if (YtDlp.Handles(request.Url)) (file, ext) = await FromPageAsync(request, tempDir, progress, ct);
            else (file, ext) = await FromFileAsync(request, tempDir, progress, ct);

            var name = RelativePath(request, ext);
            string final;
            lock (_lock)
            {
                final = Unique(Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar)));
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                File.Move(file, final);
                var (artist, title, album) = Names(request);
                var relative = Path.GetRelativePath(folder, final).Replace(Path.DirectorySeparatorChar, '/');
                var track = new DownloadedTrack(Key(request.Url), relative, title, artist, album, request.Number, request.Duration?.TotalSeconds);
                if (folder == Folder)
                {
                    _index[track.Key] = track;
                    WriteIndex(folder, _index.Values);
                }
                else
                {
                    var other = ReadIndex(folder).Where(t => t.Key != track.Key).Append(track).ToList();
                    WriteIndex(folder, other);
                }
            }
            job.File = final;
            job.Progress = 1;
            job.State = DownloadState.Done;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Failed;
            job.Error = "Stopped.";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            job.State = DownloadState.Failed;
            job.Error = ex switch
            {
                OperationCanceledException => "The server stopped answering.",
                HttpRequestException h => $"Couldn't download it: {h.Message}",
                _ => ex.Message,
            };
        }
        finally
        {
            _slots.Release();
            if (temp is not null)
            {
                try
                {
                    Directory.Delete(temp, recursive: true);
                    // The last one out leaves nothing behind (locked, so not while another is making its own).
                    var parent = Path.GetDirectoryName(temp)!;
                    lock (_lock)
                        if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            Changed?.Invoke(job);
        }
    }

    // ---- A file on a web server --------------------------------------------------------------

    private async Task<(string File, string Ext)> FromFileAsync(DownloadRequest request, string tempDir, Action<double> progress, CancellationToken ct)
    {
        if (!PlaylistFiles.IsUrl(request.Url)) throw new DownloadException("It's already on this computer.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30)); // for the answer; the body has its own stall check
        using var response = await _http.GetAsync(request.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new DownloadException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        if (response.Headers.Any(h => h.Key.StartsWith("icy-", StringComparison.OrdinalIgnoreCase))
            || type is "audio/x-mpegurl" or "audio/mpegurl" or "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/x-scpls")
            throw new DownloadException("It's a live stream (radio), which has no end to download.");
        if (type is "text/html" or "application/xhtml+xml")
        {
            if (!_ytDlp.IsAvailable) throw new DownloadException("It's a web page, not a file. " + YtDlp.NotInstalled);
            response.Dispose();
            return await FromPageAsync(request, tempDir, progress, ct);
        }

        var ext = Extension(request.Format, request.Url, response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName, type);
        var length = response.Content.Headers.ContentLength;
        var path = Path.Combine(tempDir, "download." + ext);
        await using (var output = File.Create(path))
        await using (var input = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            long total = 0;
            var lastReport = Stopwatch.StartNew();
            while (true)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                var n = await input.ReadAsync(buffer, stall.Token);
                if (n == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
                total += n;
                if (total > MaxBytes) throw new DownloadException("It's over 2 GB: a live stream, or not a track.");
                if (lastReport.ElapsedMilliseconds > 250)
                {
                    lastReport.Restart();
                    progress(length is > 0 and var l ? (double)total / l : -1);
                }
            }
            if (length is > 0 and var expected && total < expected) throw new DownloadException("The download was cut short.");
            if (total == 0) throw new DownloadException("The server sent nothing.");
        }
        return (path, ext);
    }

    /// <summary>"flac", "mp3"...: from the list, the address, the server's file name, or the type it sent.</summary>
    internal static string Extension(string? format, string url, string? fileName, string? contentType)
    {
        static string? Clean(string? e)
        {
            e = e?.Trim().Trim('"').TrimStart('.').ToLowerInvariant();
            return e is { Length: > 0 and <= 5 } && e.All(char.IsLetterOrDigit) && e is not ("view" or "php" or "aspx" or "bin") ? e : null;
        }
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        var byType = contentType switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/flac" or "audio/x-flac" => "flac",
            "audio/ogg" or "application/ogg" or "audio/vorbis" => "ogg",
            "audio/opus" => "opus",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" or "audio/aac" or "audio/aacp" => "m4a",
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/x-ms-wma" => "wma",
            "audio/aiff" or "audio/x-aiff" => "aiff",
            "audio/webm" => "webm",
            _ => null,
        };
        return Clean(format) ?? Clean(Path.GetExtension(path)) ?? Clean(Path.GetExtension(fileName ?? "")) ?? byType ?? "mp3";
    }

    // ---- A page, through yt-dlp ---------------------------------------------------------------

    private async Task<(string File, string Ext)> FromPageAsync(DownloadRequest request, string tempDir, Action<double> progress, CancellationToken ct)
    {
        if (!_ytDlp.IsAvailable) throw new DownloadException(YtDlp.NotInstalled);
        var (file, codec) = await _ytDlp.DownloadAsync(request.Url, tempDir, progress, ct);
        var ext = CodecExtension(codec) ?? Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0) ext = "audio";

        // Into the container its codec belongs in (Opus in .opus, AAC in .m4a), copied, not converted, with tags.
        var ffmpeg = _fakeFfmpeg ? "ffmpeg" : Programs.Find("ffmpeg");
        if (ffmpeg is null) return (file, Path.GetExtension(file).TrimStart('.'));
        var (artist, title, album) = Names(request);
        var tagged = Path.Combine(tempDir, "tagged." + ext);
        List<string> args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", file, "-map", "0:a:0", "-c", "copy", "-map_metadata", "-1",
            "-metadata", "title=" + title, "-metadata", "artist=" + artist];
        if (album is not null) args.AddRange(["-metadata", "album=" + album]);
        if (request.Number is { } n) args.AddRange(["-metadata", "track=" + n.ToString(CultureInfo.InvariantCulture)]);
        args.Add(tagged);
        var exit = await (_ffmpeg ?? RunTool)(ffmpeg, args, ct);
        if (exit == 0 && File.Exists(tagged) && new FileInfo(tagged).Length > 0) return (tagged, ext);
        Trace.WriteLine($"ffmpeg couldn't tag {request.Url} (exit {exit}); keeping yt-dlp's file.");
        return (file, Path.GetExtension(file).TrimStart('.'));
    }

    internal static string? CodecExtension(string? codec) => codec?.ToLowerInvariant() switch
    {
        null => null,
        "opus" => "opus",
        "vorbis" => "ogg",
        "mp3" => "mp3",
        "flac" => "flac",
        var c when c.StartsWith("mp4a", StringComparison.Ordinal) || c == "aac" => "m4a",
        _ => null,
    };

    private static async Task<int> RunTool(string program, IReadOnlyList<string> args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null) return -1;
        var drain = Task.WhenAll(process.StandardOutput.ReadToEndAsync(ct), process.StandardError.ReadToEndAsync(ct));
        try
        {
            await process.WaitForExitAsync(ct);
            await drain;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }
        return process.ExitCode;
    }

    // ---- Names --------------------------------------------------------------------------------

    /// <summary>
    /// Who it's by, what it's called, and the album: as given, or from an "Artist - Title" name, or
    /// (for a web page) the channel as the artist. Never empty.
    /// </summary>
    public static (string Artist, string Title, string? Album) Names(DownloadRequest r)
    {
        var title = r.Title.Trim();
        if (r.Artist is { Length: > 0 } a)
        {
            // A title that already says who it's by ("Artist - Title") loses the repeat.
            var prefix = a + " - ";
            if (title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && title.Length > prefix.Length) title = title[prefix.Length..];
            return (a.Trim(), title, Blank(r.Album));
        }
        var dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && dash < title.Length - 3) return (title[..dash].Trim(), title[(dash + 3)..].Trim(), Blank(r.Album));
        // A web page's channel stands in for the artist; then there's no album.
        if (Blank(r.Album) is { } channel) return (channel, title, null);
        return ("Unknown artist", title.Length > 0 ? title : "Untitled", null);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Artist/Album/NN Artist - Title.ext, or Artist/Artist - Title.ext without an album, with '/' between.</summary>
    public static string RelativePath(DownloadRequest request, string ext)
    {
        var (artist, title, album) = Names(request);
        var a = Safe(artist);
        var file = $"{(request.Number is > 0 and var n && album is not null ? n.ToString("00", CultureInfo.InvariantCulture) + " " : "")}{a} - {Safe(title)}";
        if (file.Length > 150) file = file[..150].TrimEnd(' ', '.');
        file += "." + ext;
        return album is not null ? $"{a}/{Safe(album)}/{file}" : $"{a}/{file}";
    }

    /// <summary>A name safe on every system: no / \ : * ? " &lt; &gt; |, controls, or trailing dots and spaces.</summary>
    public static string Safe(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name) builder.Append(c < 32 || "/\\:*?\"<>|".Contains(c) ? '_' : c);
        var safe = Regex.Replace(builder.ToString(), @"\s+", " ").Trim().TrimEnd('.', ' ');
        if (safe.Length > 80) safe = safe[..80].TrimEnd('.', ' ');
        // Windows' reserved names.
        if (Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)$", RegexOptions.IgnoreCase)) safe += "_";
        return safe.Length > 0 && safe.Trim('_').Length > 0 ? safe : "Untitled";
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    // ---- The index ----------------------------------------------------------------------------

    // Sign-in and format details in a server's address, left out of the key: a new token (signing in
    // again) mustn't make a saved track look new, and no secret is written to the folder.
    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase)
    {
        "u", "t", "s", "p", "v", "c", "f", "format", "api_key", "apikey", "x-plex-token", "static", "maxbitrate",
        "deviceid", "userid", "mediasourceid", "playsessionid", "token", "access_token",
    };

    /// <summary>A source address as the index keys it: without its tokens, and the host in lower case.</summary>
    public static string Key(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        // A page on YouTube and the like is its whole address (YouTube's v= is the video, not a version).
        var page = YtDlp.Handles(url);
        var kept = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => page || !Volatile.Contains(Uri.UnescapeDataString(p.Split('=')[0])))
            .Order(StringComparer.Ordinal);
        var query = string.Join('&', kept);
        return $"{uri.Scheme}://{uri.Host.ToLowerInvariant()}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}{uri.AbsolutePath}{(query.Length > 0 ? "?" + query : "")}";
    }

    public static IReadOnlyList<DownloadedTrack> ReadIndex(string folder)
    {
        var path = Path.Combine(folder, IndexName);
        try
        {
            if (!File.Exists(path)) return [];
            var tracks = new List<DownloadedTrack>();
            foreach (var node in JsonNode.Parse(File.ReadAllText(path))?["tracks"] as JsonArray ?? [])
            {
                if (node is not JsonObject o || Text(o, "key") is not { } key || Text(o, "file") is not { } file) continue;
                if (file.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(file)) continue; // only files inside the folder
                tracks.Add(new DownloadedTrack(key, file, Text(o, "title") ?? Path.GetFileNameWithoutExtension(file), Text(o, "artist") ?? "Unknown artist",
                    Text(o, "album"), o["number"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : null,
                    o["seconds"] is JsonValue s && s.TryGetValue<double>(out var seconds) ? seconds : null));
            }
            return tracks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.WriteLine($"Downloads index unreadable: {ex.Message}");
            return [];
        }
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static void WriteIndex(string folder, IEnumerable<DownloadedTrack> tracks)
    {
        var array = new JsonArray();
        foreach (var t in tracks.OrderBy(t => t.File, StringComparer.Ordinal))
        {
            var o = new JsonObject { ["key"] = t.Key, ["file"] = t.File, ["title"] = t.Title, ["artist"] = t.Artist };
            if (t.Album is not null) o["album"] = t.Album;
            if (t.Number is { } n) o["number"] = n;
            if (t.Seconds is { } s) o["seconds"] = Math.Round(s, 1);
            array.Add(o);
        }
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, IndexName);
        File.WriteAllText(path + ".tmp", new JsonObject { ["tracks"] = array }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

/// <summary>
/// The downloads folder as a library: Artists, Albums and All tracks, from the index (and from the
/// folders and names of any other music put there by hand). Nothing here needs the network.
/// </summary>
public sealed class DownloadsLibrary(string folder) : IMusicLibrary
{
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".ogg", ".oga", ".opus", ".m4a", ".mp4", ".aac", ".wav", ".wma", ".aif", ".aiff", ".webm", ".mka",
    };

    public MediaServer Server { get; } = new(MediaServerKind.Downloads, "Downloads", folder);

    public Task<LibraryListing> BrowseAsync(LibraryFolder? at, CancellationToken ct = default) => Task.Run(() =>
    {
        var tracks = Tracks();
        static string AlbumId(string artist, string album) => artist + "\u001f" + album;
        if (at is null)
        {
            return LibraryListing.Of(
            [
                new LibraryFolder(LibraryFolderKind.Artists, "", "Artists", MusicLibrary.Count(tracks.Select(t => t.Artist).Distinct().Count(), "artist")),
                new LibraryFolder(LibraryFolderKind.Albums, "", "Albums", MusicLibrary.Count(tracks.Where(t => t.Album is not null).Select(t => (t.Artist, t.Album)).Distinct().Count(), "album")),
                new LibraryFolder(LibraryFolderKind.Album, "*", "All tracks", MusicLibrary.Count(tracks.Count, "track")),
            ]);
        }
        return at.Kind switch
        {
            LibraryFolderKind.Artists => LibraryListing.Of(tracks.GroupBy(t => t.Artist!).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => new LibraryFolder(LibraryFolderKind.Artist, g.Key, g.Key, MusicLibrary.Join(
                    g.Any(t => t.Album is not null) ? MusicLibrary.Count(g.Where(t => t.Album is not null).Select(t => t.Album).Distinct().Count(), "album") : null,
                    MusicLibrary.Count(g.Count(), "track")))).ToList()),
            LibraryFolderKind.Artist => new LibraryListing(
                tracks.Where(t => t.Artist == at.Id && t.Album is not null).Select(t => t.Album!).Distinct().Order(StringComparer.OrdinalIgnoreCase)
                    .Select(album => new LibraryFolder(LibraryFolderKind.Album, AlbumId(at.Id, album), album, at.Id)).ToList(),
                Sorted(tracks.Where(t => t.Artist == at.Id && t.Album is null))),
            LibraryFolderKind.Albums => LibraryListing.Of(tracks.Where(t => t.Album is not null).Select(t => (t.Artist!, t.Album!)).Distinct()
                .OrderBy(p => p.Item2, StringComparer.OrdinalIgnoreCase)
                .Select(p => new LibraryFolder(LibraryFolderKind.Album, AlbumId(p.Item1, p.Item2), p.Item2, p.Item1)).ToList()),
            LibraryFolderKind.Album when at.Id == "*" => LibraryListing.Of(Sorted(tracks, byArtist: true)),
            LibraryFolderKind.Album => LibraryListing.Of(Sorted(tracks.Where(t => AlbumId(t.Artist!, t.Album ?? "") == at.Id))),
            _ => new LibraryListing([], []),
        };
    }, ct);

    private static List<StationTrack> Sorted(IEnumerable<StationTrack> tracks, bool byArtist = false) =>
        (byArtist ? tracks.OrderBy(t => t.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Album ?? "", StringComparer.OrdinalIgnoreCase) : tracks.OrderBy(_ => 0))
            .ThenBy(t => t.Number ?? int.MaxValue).ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Every track in the folder: the index's, then any other music found there.</summary>
    public List<StationTrack> Tracks()
    {
        var root = Path.GetFullPath(folder);
        var tracks = new List<StationTrack>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in Downloader.ReadIndex(root))
        {
            var path = Path.Combine(root, t.File.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            known.Add(Path.GetFullPath(path));
            tracks.Add(new StationTrack(t.Title, t.Artist, t.Album, path, 0)
            {
                Duration = t.Seconds is > 0 and var s ? TimeSpan.FromSeconds(s) : null,
                Format = Path.GetExtension(path).TrimStart('.'),
                Number = t.Number,
            });
        }
        if (!Directory.Exists(root)) return tracks;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
                .Where(f => Audio.Contains(Path.GetExtension(f)) && !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.')))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = []; }
        foreach (var file in files)
        {
            if (known.Contains(Path.GetFullPath(file))) continue;
            tracks.Add(FromPath(root, file));
        }
        return tracks;
    }

    /// <summary>A file put there by hand: Artist/Album/NN Artist - Title.ext, or as much of that as there is.</summary>
    internal static StationTrack FromPath(string root, string file)
    {
        var parts = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
        var name = Path.GetFileNameWithoutExtension(file);
        int? number = null;
        var numbered = Regex.Match(name, @"^(\d{1,3})(?:\s*[-.]\s*|\s+)(.+)$");
        if (numbered.Success)
        {
            number = int.Parse(numbered.Groups[1].Value, CultureInfo.InvariantCulture);
            name = numbered.Groups[2].Value;
        }
        var folderArtist = parts.Length >= 2 ? parts[0] : null;
        var album = parts.Length >= 3 ? parts[^2] : null;
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        var artist = dash > 0 ? name[..dash].Trim() : folderArtist ?? "Unknown artist";
        var title = dash > 0 ? name[(dash + 3)..].Trim() : name;
        return new StationTrack(title, artist, album, file, 0) { Format = Path.GetExtension(file).TrimStart('.'), Number = number };
    }
}
