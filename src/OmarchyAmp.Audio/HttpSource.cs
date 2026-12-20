using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using OmarchyAmp.Core;
using Playlist = OmarchyAmp.Core.Playlist;

namespace OmarchyAmp.Audio;

/// <summary>
/// Opens http(s) audio: radio stations, playlists that point at them (M3U, PLS), and files on
/// servers. MP3 (what nearly every station sends) is decoded in managed code with ICY "now playing"
/// titles. Anything else (AAC, Ogg, Opus, HLS) is handed to ffmpeg. Either way it comes back
/// wrapped in a <see cref="BufferedDecoder"/>.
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
            throw new IOException($"Can't connect: {ex.Message}", ex);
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
                    response.Dispose();
                    return Ffmpeg(url, null, null);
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
                var mp3 = await FirstFrameAsync(icy, response, ct);
                // A file on a server has a length and simply ends; a station has none and never should.
                var endless = response.Content.Headers.ContentLength is null;
                return new BufferedDecoder(mp3, icy, name, bitRate, response, endless);
            }

            // AAC, Ogg, Opus... ffmpeg makes its own connection.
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
    /// Reads the first MP3 frame, or gives up after <see cref="FirstAudioTimeout"/>: a station that answers and
    /// then sends nothing would otherwise hold "Connecting…" forever. Closing the response unblocks the read.
    /// </summary>
    private static async Task<Mp3StreamDecoder> FirstFrameAsync(IcyStream icy, HttpResponseMessage response, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FirstAudioTimeout);
        using var closeOnTimeout = timeout.Token.Register(response.Dispose);
        try
        {
            return await Task.Run(() => new Mp3StreamDecoder(icy), CancellationToken.None);
        }
        catch (Exception) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException($"The station answered but sent no audio for {(int)FirstAudioTimeout.TotalSeconds} seconds.");
        }
    }

    private static BufferedDecoder Ffmpeg(string url, string? name, int? bitRate) =>
        new(new FfmpegDecoder(url), null, name, bitRate);

    /// <summary>
    /// A remote MP3, Ogg Vorbis or WAV, decoded in managed code from an <see cref="HttpRangeStream"/>
    /// (so it has a length and seeks); other formats go to ffmpeg, which seeks over HTTP itself.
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
        if (kind == "ffmpeg") return new BufferedDecoder(new FfmpegDecoder(url.ToString(), probe: true), endless: false);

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
