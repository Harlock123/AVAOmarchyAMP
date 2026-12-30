using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using OmarchyAmp.Core;
using Playlist = OmarchyAmp.Core.Playlist;

namespace OmarchyAmp.Audio;

/// <summary>
/// Opens http(s) audio: radio stations, playlists that point at them (M3U, PLS), and files on
/// servers. MP3 (what nearly every station sends) is decoded in managed code with ICY "now playing"
/// titles. Anything else (AAC, Ogg, Opus, HLS) goes to the built-in FFmpeg (<see cref="LibAv"/>), fed by
/// this connection (an AAC station keeps its titles too), or, in a build without it, to an installed
/// ffmpeg. Either way it comes back wrapped in a <see cref="BufferedDecoder"/>.
/// </summary>
public static class HttpSource
{
    /// <summary>One client for everything (it pools connections). No overall timeout: streams never end.</summary>
    public static HttpClient Client { get; } = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(MusicLibrary.ClientName, MusicLibrary.ClientVersion));
        return client;
    }

    public static IAudioDecoder Open(string url, CancellationToken ct = default) => OpenAsync(url, ct).GetAwaiter().GetResult();

    public static async Task<IAudioDecoder> OpenAsync(string url, CancellationToken ct = default, int depth = 0)
    {
        if (depth > 3) throw new InvalidDataException("Too many playlists pointing at playlists.");

        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Icy-MetaData", "1");
        HttpResponseMessage response;
        try
        {
            response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The station didn't answer.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Can't connect: {Problem.ReasonFor(ex)}", ex);
        }

        try
        {
            if (!response.IsSuccessStatusCode)
                throw new IOException($"The server said {(int)response.StatusCode} {response.ReasonPhrase}.");

            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            var path = response.RequestMessage?.RequestUri?.AbsolutePath ?? new Uri(url).AbsolutePath;

            if (IsPlaylist(type, path))
            {
                var text = await ReadSmallAsync(response, ct);
                if (PlaylistFiles.IsHls(text))
                {
                    var playlistUri = response.RequestMessage?.RequestUri ?? new Uri(url);
                    response.Dispose();
                    if (!LibAv.IsAvailable) return Ffmpeg(url, null, null);
                    return await OpenHlsAsync(playlistUri, text, null, null, ct);
                }
                var first = PlaylistFiles.Parse(text, response.RequestMessage?.RequestUri?.ToString() ?? url)
                    .FirstOrDefault(e => PlaylistFiles.IsUrl(e.Location))
                    ?? throw new InvalidDataException("The playlist has no stream in it.");
                response.Dispose();
                return await OpenAsync(first.Location, ct, depth + 1);
            }

            // A web page rather than audio: yt-dlp may know the site.
            if (type is "text/html" or "application/xhtml+xml")
            {
                response.Dispose();
                if (!YtDlp.Default.IsAvailable)
                    throw new InvalidDataException("That address is a web page, not audio. With yt-dlp installed, pages from YouTube, SoundCloud, Bandcamp and many other sites play too.");
                return await WebSource.OpenAsync(url, YtDlp.Default, ct);
            }

            // A file on a server (a known length and range support, not a station): open it as a seekable file.
            var length = response.Content.Headers.ContentLength;
            var ranges = response.Headers.AcceptRanges.Contains("bytes");
            var finalUrl = response.RequestMessage?.RequestUri ?? new Uri(url);
            if (length > 0 && ranges && Header(response, "icy-metaint") is null)
            {
                if (OpenRemoteFile(finalUrl, length.Value, type, path) is { } file)
                {
                    response.Dispose(); // the range stream makes its own requests
                    return file;
                }
            }

            var name = Header(response, "icy-name");
            var bitRate = int.TryParse(Header(response, "icy-br")?.Split(',')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var br) ? br : (int?)null;

            if (type is "audio/mpeg" or "audio/mp3" or "audio/mpeg3" || (type is "" or "application/octet-stream" && path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)))
            {
                var stream = await response.Content.ReadAsStreamAsync(ct);
                var metaInt = int.TryParse(Header(response, "icy-metaint"), out var mi) ? mi : 0;
                var icy = new IcyStream(stream, metaInt);
                var mp3 = await FirstAudioAsync(() => new Mp3StreamDecoder(icy), response, ct);
                // A file on a server has a length and simply ends; a station has none and never should.
                var endless = response.Content.Headers.ContentLength is null;
                return new BufferedDecoder(mp3, icy, name, bitRate, response, endless);
            }

            // AAC, Ogg, Opus...: the built-in FFmpeg reads this same connection (ICY titles and all).
            if (LibAv.IsAvailable)
            {
                var stream = await response.Content.ReadAsStreamAsync(ct);
                var metaInt = int.TryParse(Header(response, "icy-metaint"), out var mi) ? mi : 0;
                var icy = new IcyStream(stream, metaInt);
                var hint = LibAv.FormatFor(type);
                var decoder = await FirstAudioAsync(() => new LibAvDecoder(icy, hint), response, ct);
                var endless = response.Content.Headers.ContentLength is null;
                return new BufferedDecoder(decoder, icy, name, bitRate ?? decoder.BitRateKbps, response, endless);
            }
            // Without it, an installed ffmpeg makes its own connection.
            response.Dispose();
            return Ffmpeg(url, name, bitRate);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>How long a station that has answered may take to send its first sound.</summary>
    public static readonly TimeSpan FirstAudioTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Opens a decoder, which reads the first audio, or gives up after <see cref="FirstAudioTimeout"/>: a station
    /// that answers and then sends nothing would otherwise hold "Connecting…" forever. Closing
    /// <paramref name="connection"/> (the response, or the HLS stream) unblocks the read.
    /// </summary>
    private static async Task<T> FirstAudioAsync<T>(Func<T> open, IDisposable connection, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FirstAudioTimeout);
        using var closeOnTimeout = timeout.Token.Register(connection.Dispose);
        try
        {
            return await Task.Run(open, CancellationToken.None);
        }
        catch (Exception) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException($"The station answered but sent no audio for {(int)FirstAudioTimeout.TotalSeconds} seconds.");
        }
    }

    private static BufferedDecoder Ffmpeg(string url, string? name, int? bitRate) =>
        new(new FfmpegDecoder(url), null, name, bitRate);

    /// <summary>An HLS station (or recording), decoded by the built-in FFmpeg.</summary>
    private static async Task<BufferedDecoder> OpenHlsAsync(Uri uri, string text, IReadOnlyDictionary<string, string>? headers, string? name, CancellationToken ct)
    {
        var hls = await HlsStream.OpenAsync(Client, uri, text, headers, ct);
        try
        {
            var decoder = await FirstAudioAsync(() => new LibAvDecoder(hls, duration: hls.Duration), hls, ct);
            return new BufferedDecoder(decoder, null, name, decoder.BitRateKbps, null, endless: hls.IsLive);
        }
        catch
        {
            hls.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The audio behind a web page, at the address yt-dlp found (with the headers it says the server wants), decoded
    /// by the built-in FFmpeg: an HLS playlist, a file fetched in ranges (so it seeks), or a plain stream.
    /// </summary>
    public static async Task<BufferedDecoder> OpenMediaAsync(string url, IReadOnlyDictionary<string, string>? headers, string? name, TimeSpan? duration, bool live, CancellationToken ct = default)
    {
        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddHeaders(request, headers);
        HttpResponseMessage response;
        try
        {
            response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The server didn't answer.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Can't connect: {Problem.ReasonFor(ex)}", ex);
        }
        try
        {
            if (!response.IsSuccessStatusCode) throw new IOException($"The server said {(int)response.StatusCode} {response.ReasonPhrase}.");
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            var finalUri = response.RequestMessage?.RequestUri ?? new Uri(url);
            if (IsPlaylist(type, finalUri.AbsolutePath))
            {
                var text = await ReadSmallAsync(response, ct);
                response.Dispose();
                return await OpenHlsAsync(finalUri, text, headers, name, ct);
            }
            var length = response.Content.Headers.ContentLength;
            if (!live && length > 0 && response.Headers.AcceptRanges.Contains("bytes"))
            {
                response.Dispose();
                var file = new HttpRangeStream(Client, finalUri, length.Value, headers);
                var decoder = await FirstAudioAsync(() => new LibAvDecoder(file, duration: duration), file, ct);
                return new BufferedDecoder(decoder, null, name, decoder.BitRateKbps, null, endless: false);
            }
            var stream = await response.Content.ReadAsStreamAsync(ct);
            var plain = await FirstAudioAsync(() => new LibAvDecoder(stream, LibAv.FormatFor(type), duration: duration), response, ct);
            return new BufferedDecoder(plain, null, name, plain.BitRateKbps, response, endless: live);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Puts the headers a server wants (yt-dlp says which) on a request; its own User-Agent replaces ours.</summary>
    internal static void AddHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null) return;
        foreach (var (key, value) in headers)
        {
            if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) request.Headers.UserAgent.Clear();
            if (!request.Headers.TryAddWithoutValidation(key, value)) request.Content?.Headers.TryAddWithoutValidation(key, value);
        }
    }

    /// <summary>
    /// A remote MP3, Ogg Vorbis or WAV, decoded in managed code from an <see cref="HttpRangeStream"/>
    /// (so it has a length and seeks); other formats to the built-in FFmpeg, from the same kind of stream (or, without
    /// it, to an installed ffmpeg, which seeks over HTTP itself).
    /// Null if it isn't audio we recognise (the caller then treats it as a stream).
    /// </summary>
    private static BufferedDecoder? OpenRemoteFile(Uri url, long length, string type, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var kind = type switch
        {
            "audio/mpeg" or "audio/mp3" or "audio/mpeg3" => ".mp3",
            "audio/ogg" or "audio/vorbis" or "application/ogg" => ".ogg",
            "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
            _ when ext is ".mp3" or ".ogg" or ".oga" or ".wav" => ext,
            _ when type.StartsWith("audio/", StringComparison.Ordinal) || Playlist.IsSupported(path) => "ffmpeg",
            _ => null,
        };
        if (kind is null) return null;
        if (kind == "ffmpeg")
        {
            if (!LibAv.IsAvailable) return new BufferedDecoder(new FfmpegDecoder(url.ToString(), probe: true), endless: false);
            var remote = new HttpRangeStream(Client, url, length);
            return new BufferedDecoder(new LibAvDecoder(remote), endless: false); // closes the stream if it can't open
        }

        var stream = new HttpRangeStream(Client, url, length);
        try
        {
            IAudioDecoder decoder = kind switch
            {
                ".mp3" => new Mp3Decoder(stream),
                ".wav" => new WavDecoder(stream, url.ToString()),
                _ => new VorbisDecoder(stream),
            };
            return new BufferedDecoder(decoder, endless: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static bool IsPlaylist(string type, string path) =>
        type is "audio/x-mpegurl" or "audio/mpegurl" or "application/x-mpegurl" or "application/vnd.apple.mpegurl" or "audio/x-scpls" or "application/pls+xml"
        || PlaylistFiles.IsPlaylistPath(path);

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? values.FirstOrDefault()?.Trim()
            : null;

    /// <summary>A playlist body, capped at 1 MB (anything bigger isn't a playlist).</summary>
    private static async Task<string> ReadSmallAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[1 << 20];
        var total = 0;
        int n;
        while (total < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += n;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }
}
