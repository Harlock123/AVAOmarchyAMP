using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OmarchyAmp.Audio;
using Xunit;

namespace OmarchyAmp.Tests;

/// <summary>
/// The built-in FFmpeg (native/ffmpeg): every format it's there for, as a station (no seeking) and as a file,
/// its errors, and HLS end to end through a local server. Fixtures/audio holds one second of 440 Hz (at 1/8) in each.
/// </summary>
public class LibAvTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name);

    /// <summary>In CI the library is always built; a development checkout may not have run native/ffmpeg/build.sh.</summary>
    private static void RequireLibAv()
    {
        if (LibAv.IsAvailable) return;
        Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI must build the built-in FFmpeg (native/ffmpeg/build.sh).");
        Assert.Skip("The built-in FFmpeg isn't built here: run native/ffmpeg/build.sh system.");
    }

    [Fact]
    public void AFileTheBuiltInOneRejectsGoesToAnInstalledFfmpeg()
    {
        RequireLibAv();
        // Not audio at all, so the built-in FFmpeg turns it down, as it would a codec left out of the build.
        var path = Path.Combine(Path.GetTempPath(), $"amp-not-audio-{Guid.NewGuid():N}.flac");
        File.WriteAllText(path, string.Concat(Enumerable.Repeat("this is not a FLAC file\n", 200)));
        try
        {
            if (FfmpegDecoder.Find("ffmpeg") is null)
            {
                // Nothing to fall back to: the built-in one's reason stands.
                Assert.Throws<InvalidDataException>(() => AudioDecoders.Open(path));
                return;
            }
            using var decoder = AudioDecoders.Open(path);
            Assert.IsType<FfmpegDecoder>(decoder);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheLibraryLoads()
    {
        RequireLibAv();
        Assert.Matches(@"^n?\d+\.\d", LibAv.Version); // "9.1" (a distribution's own build says "n9.1")
    }

    [Theory]
    [InlineData("tone.aac", "aac")]
    [InlineData("tone.opus", "opus")]
    [InlineData("tone.flac", "flac")]
    [InlineData("tone.m4a", "aac")]
    [InlineData("tone.wma", "wmav2")]
    [InlineData("tone.ts", "aac")]
    public void DecodesAsAStation(string file, string codec)
    {
        RequireLibAv();
        using var decoder = new LibAvDecoder(new OneWayStream(File.ReadAllBytes(Fixture(file))));
        Assert.Equal(codec, decoder.Codec);
        Assert.Null(decoder.TotalFrames);
        var (frames, peak) = Drain(decoder);
        Assert.InRange(frames, 40_000, 48_000); // one second, give or take an encoder's priming
        Assert.InRange(peak, 0.05f, 0.2f);       // the tone (at 1/8, less 3 dB spread over two channels): not silence or noise
    }

    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone.m4a")]
    [InlineData("tone.opus")]
    public void DecodesAndSeeksAFile(string file)
    {
        RequireLibAv();
        using var decoder = LibAvDecoder.OpenFile(Fixture(file));
        Assert.InRange(decoder.TotalFrames ?? 0, 43_000, 46_000);
        decoder.Seek(44_100 / 2);
        var (frames, peak) = Drain(decoder);
        Assert.InRange(frames, 18_000, 26_000); // the second half
        Assert.True(peak > 0.05f);
    }

    [Fact]
    public void NotAudioIsAnErrorThatSaysSo()
    {
        RequireLibAv();
        var junk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<html>not a radio station</html>\n", 400)));
        var ex = Assert.Throws<InvalidDataException>(() => new LibAvDecoder(new OneWayStream(junk)));
        Assert.StartsWith("Not audio this player can read", ex.Message);
    }

    [Fact]
    public void ALostConnectionIsAnIOErrorWithItsReason()
    {
        RequireLibAv();
        var bytes = File.ReadAllBytes(Fixture("tone.aac"));
        using var decoder = new LibAvDecoder(new OneWayStream(bytes, failAfter: bytes.Length / 2));
        var ex = Assert.Throws<IOException>(() => Drain(decoder));
        Assert.Equal("Connection reset by the test.", ex.Message);
    }

    [Fact]
    public async Task DisposingDuringAReadDoesNotCrash()
    {
        RequireLibAv();
        // Three seconds, so opening (which looks at up to two) is done before it goes quiet.
        var stalled = new StallingStream(Enumerable.Repeat(File.ReadAllBytes(Fixture("tone.aac")), 3).SelectMany(b => b).ToArray());
        var decoder = new LibAvDecoder(stalled);
        var ct = TestContext.Current.CancellationToken;
        var reader = Task.Run(() =>
        {
            var buffer = new float[4096];
            try { while (decoder.Read(buffer) > 0) { } }
            catch (IOException) { }
        }, ct);
        Assert.True(stalled.Stalled.Wait(TimeSpan.FromSeconds(10), ct));
        decoder.Dispose(); // closes the stream under the read, then frees FFmpeg once it's out
        await reader.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    // ---- Over HTTP -------------------------------------------------------------------------------

    [Fact]
    public async Task AnAacStationPlaysWithItsTitles()
    {
        RequireLibAv();
        var aac = File.ReadAllBytes(Fixture("tone.aac"));
        var audio = Enumerable.Repeat(aac, 3).SelectMany(b => b).ToArray();
        const int metaInt = 2000;
        using var server = new LocalServer();
        server.Add("/stream", "audio/aacp", WithIcy(audio, metaInt, "StreamTitle='Artist - Song';"),
            ("icy-metaint", metaInt.ToString()), ("icy-name", "Test FM"));

        using var decoder = (BufferedDecoder)await HttpSource.OpenAsync(server.Url("/stream"), TestContext.Current.CancellationToken);
        var (frames, peak) = DrainLive(decoder);
        Assert.InRange(frames, 3 * 40_000, 3 * 48_000);
        Assert.True(peak > 0.05f);
        Assert.Equal("Test FM", decoder.StationName);
        Assert.Equal("Artist - Song", decoder.Title);
        Assert.Equal("The station stopped sending.", decoder.Error); // a station that ends has dropped
    }

    [Fact]
    public async Task HlsPlaysThroughAMasterPlaylistWithEncryptionAndId3()
    {
        RequireLibAv();
        var ts = File.ReadAllBytes(Fixture("tone.ts"));
        var key = RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = key;
        var encrypted = aes.EncryptCbc(ts, HlsStream.SequenceIv(8), PaddingMode.PKCS7);

        using var server = new LocalServer();
        server.Add("/live/master.m3u8", "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("""
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2"
            video/hi.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=64000,CODECS="mp4a.40.2"
            audio/lo.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS="mp4a.40.2"
            audio/hi.m3u8
            """));
        server.Add("/live/audio/hi.m3u8", "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("""
            #EXTM3U
            #EXT-X-TARGETDURATION:1
            #EXT-X-MEDIA-SEQUENCE:7
            #EXTINF:1.0,
            one.ts
            #EXT-X-KEY:METHOD=AES-128,URI="/keys/k1"
            #EXTINF:1.0,
            two.ts
            #EXT-X-KEY:METHOD=NONE
            #EXTINF:1.0,
            three.ts
            #EXT-X-ENDLIST
            """));
        server.Add("/live/audio/one.ts", "video/mp2t", ts);
        server.Add("/live/audio/two.ts", "video/mp2t", encrypted);
        server.Add("/live/audio/three.ts", "video/mp2t", ts);
        server.Add("/keys/k1", "application/octet-stream", key);

        using var decoder = (BufferedDecoder)await HttpSource.OpenAsync(server.Url("/live/master.m3u8"), TestContext.Current.CancellationToken);
        Assert.False(decoder.IsLive); // it has an end
        var (frames, peak) = DrainLive(decoder);
        Assert.InRange(frames, 3 * 40_000, 3 * 48_000);
        Assert.True(peak > 0.05f);
        Assert.Null(decoder.Error);
        Assert.DoesNotContain("/live/video/hi.m3u8", server.Requested);
    }

    [Fact]
    public async Task HlsRawAacSegmentsLoseTheirId3Tags()
    {
        RequireLibAv();
        var aac = File.ReadAllBytes(Fixture("tone.aac"));
        // A raw-AAC HLS segment opens with an ID3 tag holding its timestamp (here 20 bytes of it).
        var id3 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 20 }.Concat(new byte[20]).ToArray();
        var segment = id3.Concat(aac).ToArray();
        using var server = new LocalServer();
        server.Add("/a.m3u8", "application/x-mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\ns1.aac\n#EXTINF:1,\ns2.aac\n#EXT-X-ENDLIST\n"));
        server.Add("/s1.aac", "audio/aac", segment);
        server.Add("/s2.aac", "audio/aac", segment);
        using var decoder = (BufferedDecoder)await HttpSource.OpenAsync(server.Url("/a.m3u8"), TestContext.Current.CancellationToken);
        var (frames, _) = DrainLive(decoder);
        Assert.InRange(frames, 2 * 40_000, 2 * 48_000);
        Assert.Null(decoder.Error);
    }

    // ---- Playlists -------------------------------------------------------------------------------

    private static readonly Uri Base = new("https://radio.example/hls/index.m3u8");

    [Fact]
    public void AMasterPlaylistPrefersAnAudioRendition()
    {
        var text = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",DEFAULT=NO,URI="en/alt.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Main",DEFAULT=YES,URI="en/main.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=640x360,AUDIO="aud"
            v.m3u8
            """;
        Assert.Equal("https://radio.example/hls/en/main.m3u8", HlsStream.ChooseVariant(text, Base)?.ToString());
    }

    [Fact]
    public void AMasterPlaylistOfVideoTakesTheSmallest()
    {
        var text = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,CODECS="avc1.640028,mp4a.40.2"
            big.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=300000,CODECS="avc1.42c00d,mp4a.40.2"
            small.m3u8
            """;
        Assert.Equal("https://radio.example/hls/small.m3u8", HlsStream.ChooseVariant(text, Base)?.ToString());
    }

    [Fact]
    public void AMediaPlaylistReadsSequenceRangesKeysAndMaps()
    {
        var text = """
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXT-X-MEDIA-SEQUENCE:100
            #EXT-X-MAP:URI="init.mp4",BYTERANGE="700@0"
            #EXTINF:6.0,
            #EXT-X-BYTERANGE:1000@700
            all.mp4
            #EXT-X-KEY:METHOD=AES-128,URI="https://keys.example/k",IV=0x000102030405060708090a0b0c0d0e0f
            #EXTINF:5.5,
            #EXT-X-BYTERANGE:500
            all.mp4
            file:///etc/passwd
            """;
        var playlist = HlsStream.ParseMedia(text, Base);
        Assert.False(playlist.Ended);
        Assert.Equal(6, playlist.TargetDuration);
        Assert.Equal(2, playlist.Segments.Count); // not the file: address
        var (first, second) = (playlist.Segments[0], playlist.Segments[1]);
        Assert.Equal(100, first.Sequence);
        Assert.Equal(new HlsStream.ByteRange(1000, 700), first.Range);
        Assert.Equal(new HlsStream.ByteRange(700, 0), first.MapRange);
        Assert.Equal("https://radio.example/hls/init.mp4", first.Map?.ToString());
        Assert.Null(first.Key);
        Assert.Equal(101, second.Sequence);
        Assert.Equal(new HlsStream.ByteRange(500, 1700), second.Range); // carries on from the last
        Assert.Equal(5.5, second.Duration);
        Assert.Equal(Convert.FromHexString("000102030405060708090a0b0c0d0e0f"), second.Key?.Iv);
    }

    [Fact]
    public void DrmIsSaidPlainly()
    {
        var ex = Assert.Throws<NotSupportedException>(() => HlsStream.ParseMedia("#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://x\"\n#EXTINF:6,\na.ts\n", Base));
        Assert.Contains("DRM", ex.Message);
    }

    [Fact]
    public void Id3TagsAndSequenceIvs()
    {
        byte[] tagged = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 2, 9, 9, 0xFF, 0xF1];
        Assert.Equal([0xFF, 0xF1], HlsStream.SkipId3(tagged));
        byte[] plain = [0x47, 1, 2];
        Assert.Same(plain, HlsStream.SkipId3(plain));
        Assert.Equal(Convert.FromHexString("00000000000000000000000000000102"), HlsStream.SequenceIv(258));
    }

    [Theory]
    [InlineData("audio/aacp", "aac")]
    [InlineData("audio/AAC", "aac")]
    [InlineData("application/ogg", "ogg")]
    [InlineData("video/MP2T", "mpegts")]
    [InlineData("audio/mp4", null)]
    [InlineData(null, null)]
    public void ContentTypesNameTheirDemuxer(string? type, string? format) => Assert.Equal(format, LibAv.FormatFor(type));

    // ---- Helpers ---------------------------------------------------------------------------------

    private static (long Frames, float Peak) Drain(IAudioDecoder decoder)
    {
        var buffer = new float[4096];
        long frames = 0;
        var peak = 0f;
        int n;
        while ((n = decoder.Read(buffer)) > 0)
        {
            frames += n / 2;
            for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        }
        return (frames, peak);
    }

    private static (long Frames, float Peak) DrainLive(BufferedDecoder decoder)
    {
        var buffer = new float[4096];
        long frames = 0;
        var peak = 0f;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var n = decoder.Read(buffer);
            frames += n / 2;
            for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            if (n == 0)
            {
                if (decoder.EndOfStream && decoder.BufferedSeconds <= 0) break;
                Thread.Sleep(5);
            }
        }
        return (frames, peak);
    }

    /// <summary>Audio with an ICY title block every <paramref name="metaInt"/> bytes, as a Shoutcast server sends it.</summary>
    private static byte[] WithIcy(byte[] audio, int metaInt, string title)
    {
        var text = Encoding.UTF8.GetBytes(title);
        var blocks = (text.Length + 15) / 16;
        var meta = new byte[1 + blocks * 16];
        meta[0] = (byte)blocks;
        text.CopyTo(meta, 1);
        var output = new MemoryStream();
        for (var at = 0; at < audio.Length; at += metaInt)
        {
            var n = Math.Min(metaInt, audio.Length - at);
            output.Write(audio, at, n);
            if (n == metaInt) output.Write(meta);
        }
        return output.ToArray();
    }

    /// <summary>A stream that can't seek, like a station's; optionally fails part-way, like a dropped connection.</summary>
    private sealed class OneWayStream(byte[] data, int failAfter = int.MaxValue) : Stream
    {
        private int _at;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_at >= failAfter) throw new IOException("Connection reset by the test.");
            var n = Math.Min(Math.Min(buffer.Length, data.Length - _at), 1000); // in dribs, as from a network
            data.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Gives its data, then blocks, as a station that has gone quiet does, until it's closed.</summary>
    private sealed class StallingStream(byte[] data) : Stream
    {
        private readonly ManualResetEventSlim _closed = new();
        private int _at;
        public ManualResetEventSlim Stalled { get; } = new();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_at < data.Length)
            {
                var n = Math.Min(buffer.Length, data.Length - _at);
                data.AsSpan(_at, n).CopyTo(buffer);
                _at += n;
                return n;
            }
            Stalled.Set();
            _closed.Wait();
            throw new ObjectDisposedException(nameof(StallingStream));
        }
        protected override void Dispose(bool disposing) { _closed.Set(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A web server on 127.0.0.1 serving fixed answers.</summary>
    private sealed class LocalServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, (string Type, byte[] Body, (string, string)[] Headers)> _routes = [];
        private readonly int _port;
        public List<string> Requested { get; } = [];

        public LocalServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public string Url(string path) => $"http://127.0.0.1:{_port}{path}";

        public void Add(string path, string type, byte[] body, params (string, string)[] headers)
        {
            lock (_routes) _routes[path] = (type, body, headers);
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                var path = context.Request.Url!.AbsolutePath;
                lock (Requested) Requested.Add(path);
                (string Type, byte[] Body, (string, string)[] Headers) route;
                bool found;
                lock (_routes) found = _routes.TryGetValue(path, out route);
                try
                {
                    if (!found)
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }
                    context.Response.ContentType = route.Type;
                    foreach (var (name, value) in route.Headers) context.Response.AddHeader(name, value);
                    // A station has no length; a playlist, segment or key does.
                    if (route.Type.StartsWith("audio/aacp", StringComparison.Ordinal)) context.Response.SendChunked = true;
                    else context.Response.ContentLength64 = route.Body.Length;
                    await context.Response.OutputStream.WriteAsync(route.Body, CancellationToken.None);
                    context.Response.Close();
                }
                catch (Exception) { /* the client went away */ }
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
        }
    }
}
