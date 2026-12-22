using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace OmarchyAmp.Audio;

/// <summary>
/// HLS (an .m3u8 listing short segments, refreshed while a station is live) as one continuous stream of the
/// segments' bytes, for the built-in FFmpeg to demux (MPEG-TS, raw AAC or fragmented MP4). Picks the audio
/// (an audio rendition, else the best audio-only variant, else the smallest), starts a live station three
/// segments from its end, decrypts AES-128, puts an EXT-X-MAP's init section before the segments that use it,
/// and drops the ID3 tag that starts each raw-AAC segment. SAMPLE-AES (DRM) isn't supported.
/// Reads block on the network: use it behind a <see cref="BufferedDecoder"/>.
/// </summary>
public sealed partial class HlsStream : Stream
{
    internal sealed record ByteRange(long Length, long Offset);
    internal sealed record Key(Uri Uri, byte[]? Iv);
    internal sealed record Segment(long Sequence, Uri Uri, double Duration, ByteRange? Range, Key? Key, Uri? Map, ByteRange? MapRange);
    internal sealed record MediaPlaylist(IReadOnlyList<Segment> Segments, double TargetDuration, bool Ended);

    private const int MaxPlaylist = 1 << 20;
    private const int MaxSegment = 64 << 20;
    private const int LiveStartSegments = 3;

    private readonly HttpClient _http;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly Uri _playlistUri;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Queue<Segment> _pending = new();
    private readonly Dictionary<long, Task<byte[]>> _fetching = [];
    private readonly Dictionary<Uri, Task<byte[]>> _keys = [];
    private double _target;
    private bool _ended;
    private long _next;
    private long _lastRefresh = Stopwatch.GetTimestamp();
    private long _lastNew = Stopwatch.GetTimestamp();
    private int _refreshFailures;
    private string? _mapSent;
    private byte[] _current = [];
    private int _offset;

    private HlsStream(HttpClient http, Uri playlistUri, MediaPlaylist playlist, IReadOnlyDictionary<string, string>? headers)
    {
        _http = http;
        _headers = headers;
        _playlistUri = playlistUri;
        _target = playlist.TargetDuration;
        _ended = playlist.Ended;
        IsLive = !playlist.Ended;
        if (playlist.Ended) Duration = TimeSpan.FromSeconds(playlist.Segments.Sum(s => s.Duration));
        var start = playlist.Ended ? 0 : Math.Max(0, playlist.Segments.Count - LiveStartSegments);
        foreach (var segment in playlist.Segments.Skip(start)) _pending.Enqueue(segment);
        _next = playlist.Segments.Count > 0 ? playlist.Segments[^1].Sequence + 1 : 0;
        if (_pending.Count == 0 && _ended) throw new InvalidDataException("The HLS playlist has no segments.");
    }

    /// <summary>A station (no end) rather than a recording.</summary>
    public bool IsLive { get; }

    /// <summary>A recording's length (the sum of its segments).</summary>
    public TimeSpan? Duration { get; }

    /// <summary>From a playlist already downloaded (<paramref name="text"/>, from <paramref name="uri"/>): a master playlist is followed to its audio.</summary>
    public static async Task<HlsStream> OpenAsync(HttpClient http, Uri uri, string text, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        for (var depth = 0; IsMaster(text); depth++)
        {
            if (depth >= 3) throw new InvalidDataException("Too many HLS playlists pointing at playlists.");
            uri = ChooseVariant(text, uri) ?? throw new InvalidDataException("The HLS playlist lists no streams.");
            text = await FetchTextAsync(http, uri, headers, ct);
        }
        return new HlsStream(http, uri, ParseMedia(text, uri), headers);
    }

    // ---- Reading -----------------------------------------------------------------------------------

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        while (_offset >= _current.Length)
        {
            if (NextSegment() is not { } segment) return 0;
            _current = Load(segment);
            _offset = 0;
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsSpan(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    private Segment? NextSegment()
    {
        while (true)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            if (_pending.TryDequeue(out var segment))
            {
                if (_pending.TryPeek(out var after)) Fetch(after); // the next one comes in while this one plays
                return segment;
            }
            if (_ended) return null;

            // Live: wait for the playlist to grow (half a target duration between looks, as the spec asks).
            var wait = TimeSpan.FromSeconds(Math.Clamp(_target / 2, 1, 10)) - Stopwatch.GetElapsedTime(_lastRefresh);
            if (wait > TimeSpan.Zero) _cancel.Token.WaitHandle.WaitOne(wait);
            _cancel.Token.ThrowIfCancellationRequested();
            Refresh();
            if (_pending.Count == 0 && Stopwatch.GetElapsedTime(_lastNew) > TimeSpan.FromSeconds(Math.Max(30, _target * 3)))
                throw new IOException("The station's playlist stopped growing.");
        }
    }

    private void Refresh()
    {
        _lastRefresh = Stopwatch.GetTimestamp();
        MediaPlaylist playlist;
        try
        {
            playlist = ParseMedia(FetchTextAsync(_http, _playlistUri, _headers, _cancel.Token).GetAwaiter().GetResult(), _playlistUri);
            _refreshFailures = 0;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException && ++_refreshFailures < 4)
        {
            Trace.WriteLine($"HLS playlist refresh failed ({_refreshFailures}): {ex.Message}");
            return;
        }
        _target = playlist.TargetDuration;
        _ended = playlist.Ended;
        var fresh = playlist.Segments.Where(s => s.Sequence >= _next).ToList();
        // Fell more than the playlist behind (a long stall): rejoin near its end, as at the start.
        if (fresh.Count == playlist.Segments.Count && fresh.Count > LiveStartSegments && _next > 0)
            fresh = fresh.Skip(fresh.Count - LiveStartSegments).ToList();
        foreach (var segment in fresh) _pending.Enqueue(segment);
        if (fresh.Count > 0)
        {
            _next = fresh[^1].Sequence + 1;
            _lastNew = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>A segment's bytes, decrypted, after its init section when that's new, without a leading ID3 tag.</summary>
    private byte[] Load(Segment segment)
    {
        byte[] data;
        try
        {
            data = Fetch(segment).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsLive && ex is IOException or HttpRequestException && !_cancel.IsCancellationRequested)
        {
            Trace.WriteLine($"HLS segment {segment.Sequence} skipped: {ex.Message}");
            return [];
        }
        finally
        {
            lock (_fetching) _fetching.Remove(segment.Sequence);
        }
        if (segment.Key is { } key) data = Decrypt(data, key, segment.Sequence);
        data = SkipId3(data);
        var mapId = segment.Map is null ? null : $"{segment.Map}@{segment.MapRange?.Offset}";
        if (mapId is not null && mapId != _mapSent)
        {
            var init = GetAsync(segment.Map!, segment.MapRange, MaxPlaylist).GetAwaiter().GetResult();
            if (segment.Key is { } k) init = Decrypt(init, k, segment.Sequence);
            _mapSent = mapId;
            return [.. init, .. data];
        }
        return data;
    }

    private Task<byte[]> Fetch(Segment segment)
    {
        lock (_fetching)
        {
            if (_fetching.TryGetValue(segment.Sequence, out var task)) return task;
            return _fetching[segment.Sequence] = FetchWithRetryAsync(segment);
        }
    }

    private async Task<byte[]> FetchWithRetryAsync(Segment segment)
    {
        try
        {
            return await GetAsync(segment.Uri, segment.Range, MaxSegment);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException && !_cancel.IsCancellationRequested)
        {
            await Task.Delay(500, _cancel.Token);
            return await GetAsync(segment.Uri, segment.Range, MaxSegment);
        }
    }

    private async Task<byte[]> GetAsync(Uri uri, ByteRange? range, int max)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        HttpSource.AddHeaders(request, _headers);
        if (range is not null) request.Headers.Range = new RangeHeaderValue(range.Offset, range.Offset + range.Length - 1);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new IOException($"The server said {(int)response.StatusCode} {response.ReasonPhrase}.");
            return await ReadCappedAsync(response, max, timeout.Token);
        }
        catch (TaskCanceledException) when (!_cancel.IsCancellationRequested)
        {
            throw new IOException("The server stopped answering.");
        }
    }

    private byte[] Decrypt(byte[] data, Key key, long sequence)
    {
        Task<byte[]> keyTask;
        lock (_keys)
        {
            if (!_keys.TryGetValue(key.Uri, out keyTask!) || keyTask.IsFaulted) _keys[key.Uri] = keyTask = GetAsync(key.Uri, null, 64);
        }
        var keyBytes = keyTask.GetAwaiter().GetResult();
        if (keyBytes.Length != 16) throw new InvalidDataException("The HLS key isn't 16 bytes.");
        var iv = key.Iv ?? SequenceIv(sequence);
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }

    internal static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        for (var i = 0; i < 8; i++) iv[15 - i] = (byte)(sequence >> (8 * i));
        return iv;
    }

    /// <summary>Drops ID3v2 tags at the start (raw-AAC segments open with one), which would sit mid-stream otherwise.</summary>
    internal static byte[] SkipId3(byte[] data)
    {
        var at = 0;
        while (data.Length - at >= 10 && data[at] == 'I' && data[at + 1] == 'D' && data[at + 2] == '3')
        {
            var size = (data[at + 6] & 0x7F) << 21 | (data[at + 7] & 0x7F) << 14 | (data[at + 8] & 0x7F) << 7 | (data[at + 9] & 0x7F);
            var footer = (data[at + 5] & 0x10) != 0 ? 10 : 0;
            at += 10 + size + footer;
        }
        return at == 0 ? data : at >= data.Length ? [] : data[at..];
    }

    // ---- Playlists ---------------------------------------------------------------------------------

    internal static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    /// <summary>
    /// The address to play from a master playlist: an audio rendition (the default one) when there is one, else
    /// the highest-bandwidth variant without video, else the lowest-bandwidth variant (its audio is the same).
    /// </summary>
    internal static Uri? ChooseVariant(string text, Uri baseUri)
    {
        var lines = Lines(text);
        var renditions = lines.Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            .Select(l => Attributes(l))
            .Where(a => a.GetValueOrDefault("TYPE") == "AUDIO" && a.ContainsKey("URI"))
            .ToList();
        if (renditions.Count > 0)
        {
            var pick = renditions.FirstOrDefault(a => a.GetValueOrDefault("DEFAULT") == "YES") ?? renditions[0];
            return Resolve(baseUri, pick["URI"]);
        }

        var variants = new List<(long Bandwidth, bool Video, Uri Uri)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var attrs = Attributes(lines[i]);
            var next = lines.Skip(i + 1).FirstOrDefault(l => !l.StartsWith('#'));
            if (next is null || Resolve(baseUri, next) is not { } uri) continue;
            var bandwidth = long.TryParse(attrs.GetValueOrDefault("BANDWIDTH"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
            var codecs = attrs.GetValueOrDefault("CODECS") ?? "";
            var video = attrs.ContainsKey("RESOLUTION") || VideoCodec().IsMatch(codecs);
            variants.Add((bandwidth, video, uri));
        }
        if (variants.Count == 0) return null;
        var audioOnly = variants.Where(v => !v.Video).ToList();
        return audioOnly.Count > 0 ? audioOnly.MaxBy(v => v.Bandwidth).Uri : variants.MinBy(v => v.Bandwidth).Uri;
    }

    internal static MediaPlaylist ParseMedia(string text, Uri baseUri)
    {
        var lines = Lines(text);
        long sequence = 0;
        double target = 6, duration = 0;
        var ended = false;
        ByteRange? range = null, mapRange = null;
        long rangeEnd = 0;
        Key? key = null;
        Uri? map = null;
        var segments = new List<Segment>();
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
                target = Number(line[22..]) is > 0 and var t ? t : target;
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                sequence = long.TryParse(line[22..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
                ended = true;
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                duration = Number(line[8..].Split(',')[0]) ?? 0;
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                range = Range(line[17..], rangeEnd);
                if (range is not null) rangeEnd = range.Offset + range.Length;
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var a = Attributes(line);
                var method = a.GetValueOrDefault("METHOD") ?? "NONE";
                key = method switch
                {
                    "NONE" => null,
                    "AES-128" when a.TryGetValue("URI", out var keyUri) && Resolve(baseUri, keyUri) is { } k => new Key(k, Iv(a.GetValueOrDefault("IV"))),
                    _ => throw new NotSupportedException("This station's stream is protected (DRM), which this player can't play."),
                };
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = Attributes(line);
                map = a.TryGetValue("URI", out var mapUri) ? Resolve(baseUri, mapUri) : null;
                mapRange = a.TryGetValue("BYTERANGE", out var r) ? Range(r, 0) : null;
            }
            else if (!line.StartsWith('#'))
            {
                if (Resolve(baseUri, line) is { } uri)
                    segments.Add(new Segment(sequence + segments.Count, uri, duration, range, key, map, mapRange));
                duration = 0;
                range = null;
            }
        }
        return new MediaPlaylist(segments, target, ended);
    }

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

    private static Dictionary<string, string> Attributes(string line)
    {
        var colon = line.IndexOf(':');
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (colon < 0) return result;
        foreach (Match m in Attribute().Matches(line[(colon + 1)..]))
            result[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return result;
    }

    private static Uri? Resolve(Uri baseUri, string reference) =>
        Uri.TryCreate(baseUri, reference.Trim(), out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri : null;

    private static double? Number(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static ByteRange? Range(string text, long previousEnd)
    {
        var parts = text.Trim().Split('@');
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) || length <= 0) return null;
        var offset = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : previousEnd;
        return new ByteRange(length, offset);
    }

    private static byte[]? Iv(string? hex)
    {
        if (hex is null) return null;
        var digits = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        try
        {
            var bytes = Convert.FromHexString(digits.PadLeft(32, '0'));
            return bytes.Length == 16 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"([A-Z0-9-]+)=(""[^""]*""|[^,]*)")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\b(avc1|avc3|hvc1|hev1|vp09|vp8|av01|mp4v|dvh1|dvhe)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VideoCodec();

    internal static async Task<string> FetchTextAsync(HttpClient http, Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        HttpSource.AddHeaders(request, headers);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new IOException($"The server said {(int)response.StatusCode} {response.ReasonPhrase}.");
            return System.Text.Encoding.UTF8.GetString(await ReadCappedAsync(response, MaxPlaylist, timeout.Token));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The server stopped answering.");
        }
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("An HLS part is too big.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + n > max) throw new InvalidDataException("An HLS part is too big.");
            memory.Write(buffer, 0, n);
        }
        return memory.ToArray();
    }

    // ---- Stream plumbing ---------------------------------------------------------------------------

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cancel.Cancel();
        base.Dispose(disposing);
    }
}
