using System.Text;
using OmarchyAmp.Audio;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class RadioTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("omarchyamp-radio").FullName;

    [Fact]
    public void M3u_keeps_titles_and_resolves_relative_entries()
    {
        var entries = PlaylistFiles.Parse("""
            #EXTM3U
            #EXTINF:-1,Lofi
            https://radio.cliamp.stream/lofi/stream
            # a comment
            music/song.mp3
            #EXTINF:123,Artist - Song
            /abs/other.ogg
            """, "/home/me/lists");
        Assert.Equal(3, entries.Count);
        Assert.Equal(new PlaylistEntry("https://radio.cliamp.stream/lofi/stream", "Lofi"), entries[0]);
        Assert.Equal(Path.GetFullPath("/home/me/lists/music/song.mp3"), entries[1].Location);
        Assert.Null(entries[1].Title);
        Assert.Equal("Artist - Song", entries[2].Title);
    }

    [Fact]
    public void Pls_is_read_in_number_order_and_relative_urls_resolve()
    {
        var entries = PlaylistFiles.Parse("""
            [playlist]
            File2=b/stream
            Title2=Second
            File1=https://example.com/one
            Title1=First
            NumberOfEntries=2
            """, "https://host.example/lists/radio.pls");
        Assert.Equal(["https://example.com/one", "https://host.example/lists/b/stream"], entries.Select(e => e.Location));
        Assert.Equal(["First", "Second"], entries.Select(e => e.Title));
        Assert.True(PlaylistFiles.IsHls("#EXTM3U\n#EXT-X-VERSION:3\nseg1.ts"));
    }

    [Fact]
    public void The_playlist_takes_urls_and_local_playlist_files()
    {
        File.WriteAllBytes(Path.Combine(_dir, "a.mp3"), []);
        File.WriteAllText(Path.Combine(_dir, "mix.m3u"), "#EXTINF:-1,Synthwave\nhttps://radio.cliamp.stream/synthwave/stream\na.mp3\nmissing.mp3\n");
        var list = new Playlist();
        Assert.Equal(2, list.Add([Path.Combine(_dir, "mix.m3u")]));
        Assert.Equal(["Synthwave", "a"], list.Tracks.Select(t => t.Title));
        Assert.True(list.Tracks[0].IsStream);
        Assert.False(list.Tracks[1].IsStream);

        list.Add(["https://example.com/music/Some%20Song.mp3", "https://ice.example.com/stream"]);
        Assert.Equal("Some Song", list.Tracks[2].Title);
        Assert.Equal("ice.example.com/stream", list.Tracks[3].Title);
    }

    [Fact]
    public void Icy_metadata_is_stripped_and_titles_reported()
    {
        const int metaInt = 16;
        var audio = Enumerable.Range(0, 40).Select(i => (byte)i).ToArray();
        var raw = new MemoryStream();
        raw.Write(audio, 0, 16); WriteMeta(raw, "StreamTitle='Artist - Song';StreamUrl='';");
        raw.Write(audio, 16, 16); raw.WriteByte(0); // an empty block: nothing new
        raw.Write(audio, 32, 8);
        raw.Position = 0;

        using var icy = new IcyStream(raw, metaInt);
        var titles = new List<string>();
        icy.TitleChanged += titles.Add;
        var got = new MemoryStream();
        icy.CopyTo(got, 7); // odd-sized reads straddle the blocks
        Assert.Equal(audio, got.ToArray());
        Assert.Equal(["Artist - Song"], titles);
        Assert.Null(IcyStream.ParseTitle(Encoding.UTF8.GetBytes("StreamTitle='';")));
        Assert.Equal("Café", IcyStream.ParseTitle(Encoding.Latin1.GetBytes("StreamTitle='Café';")));
    }

    private static void WriteMeta(Stream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var blocks = (bytes.Length + 15) / 16;
        s.WriteByte((byte)blocks);
        s.Write(bytes);
        s.Write(new byte[blocks * 16 - bytes.Length]);
    }

    [Fact]
    public void Mp3_headers_parse()
    {
        Assert.True(Mp3Header.TryParse([0xFF, 0xFB, 0x90, 0x64], out var h)); // MPEG-1 layer III, 128 kbps, 44.1 kHz
        Assert.Equal(44100, h.SampleRate);
        Assert.Equal(128000, h.BitRate);
        Assert.Equal(417, h.FrameLength);
        Assert.Equal(1152, h.SampleCount);
        Assert.True(Mp3Header.TryParse([0xFF, 0xF3, 0x92, 0xC4], out h)); // MPEG-2 layer III, 22.05 kHz, padded
        Assert.Equal(22050, h.SampleRate);
        Assert.Equal(576, h.SampleCount);
        Assert.False(Mp3Header.TryParse([0xFF, 0xFB, 0xF0, 0x64], out _)); // bad bit rate
        Assert.False(Mp3Header.TryParse([0x49, 0x44, 0x33, 0x04], out _)); // "ID3"
    }

    [Fact]
    public void The_stream_decoder_matches_nlayer_and_skips_junk_and_tags()
    {
        var path = Path.Combine(_dir, "tone.mp3");
        if (!MakeMp3(path)) return; // no ffmpeg here to make a test file
        var mp3 = File.ReadAllBytes(path);

        float[] reference;
        using (var file = new Mp3Decoder(path)) reference = ReadAll(file);

        // Junk before it, as when joining a stream mid-frame.
        var junk = new byte[] { 0xFF, 0x00, 0x12, 0xFF, 0xE0, 0x55, 0x99 };
        using var stream = new Mp3StreamDecoder(new MemoryStream([.. junk, .. mp3]));
        var streamed = ReadAll(stream);
        Assert.Equal(44100, stream.SampleRate);
        // Same audio as NLayer's own file decoder: the junk, the ID3 tag and the Info frame are all skipped.
        Assert.Equal(reference.Length, streamed.Length);
        for (var i = 0; i < reference.Length; i += 997) Assert.Equal(reference[i], streamed[i], 4);
        Assert.True(reference.Skip(reference.Length / 2).Take(1000).Any(x => Math.Abs(x) > 0.01), "the test tone shouldn't be silent");
        Assert.Throws<NotSupportedException>(() => stream.Seek(0));
    }

    [Fact]
    public async Task The_buffer_waits_for_enough_audio_then_plays_to_the_end()
    {
        var inner = new SlowDecoder(totalFrames: 44100 * 3, delayMs: 5);
        using var buffered = new BufferedDecoder(inner, endless: false);
        var buf = new float[4096];
        Assert.True(buffered.IsBuffering);
        // Nothing is handed out until the prebuffer is full.
        Assert.Equal(0, buffered.Read(buf));
        Assert.False(buffered.EndOfStream);

        long total = 0;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!(buffered.EndOfStream && buffered.BufferedSeconds == 0) && DateTime.UtcNow < deadline)
        {
            var n = buffered.Read(buf);
            if (n == 0) await Task.Delay(5, TestContext.Current.CancellationToken);
            total += n;
        }
        Assert.Equal(44100L * 3 * 2, total);
        Assert.Null(buffered.Error);
    }

    [Fact]
    public async Task An_endless_stream_that_ends_counts_as_a_drop()
    {
        using var buffered = new BufferedDecoder(new SlowDecoder(4410, 0), endless: true);
        for (var i = 0; i < 200 && !buffered.EndOfStream; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(buffered.EndOfStream);
        Assert.NotNull(buffered.Error);
    }

    [Fact]
    public async Task A_station_that_sends_nothing_stalls_into_an_error()
    {
        using var inner = new SilentDecoder();
        using var buffered = new BufferedDecoder(inner, endless: true, stallTimeout: TimeSpan.FromMilliseconds(150));
        var buf = new float[1024];
        Assert.Equal(0, buffered.Read(buf));
        Assert.False(buffered.EndOfStream); // a moment of nothing isn't the end
        for (var i = 0; i < 100 && !buffered.EndOfStream; i++)
        {
            buffered.Read(buf);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(buffered.EndOfStream);
        Assert.Contains("sent no audio", buffered.Error);
    }

    [Fact]
    public async Task A_file_on_a_server_never_stalls()
    {
        using var inner = new SilentDecoder();
        using var buffered = new BufferedDecoder(inner, endless: false, stallTimeout: TimeSpan.FromMilliseconds(50));
        var buf = new float[1024];
        for (var i = 0; i < 20; i++)
        {
            buffered.Read(buf);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.False(buffered.EndOfStream);
        Assert.Null(buffered.Error);
    }

    [Theory]
    [InlineData("[https @ 0x55d0c2a3f1c0] HTTP error 403 Forbidden", "HTTP error 403 Forbidden")]
    [InlineData("https://radio.example/live.aac: Server returned 404 Not Found", "Server returned 404 Not Found")]
    [InlineData("Connection timed out", "Connection timed out")]
    [InlineData("   ", null)]
    public void Ffmpeg_error_lines_are_tidied(string line, string? tidy) => Assert.Equal(tidy, FfmpegDecoder.Tidy(line));

    [Fact]
    public void Station_lists_parse()
    {
        var cliamp = RadioDirectory.ParseCliampStations("""
            {"stations":[{"id":"lofi","name":"Lofi","description":"Lofi 24/7","genre":"Lofi","stream":"https://radio.cliamp.stream/lofi/stream"},
                         {"id":"bad","name":"No stream"}]}
            """);
        Assert.Equal([new RadioStation("Lofi", "https://radio.cliamp.stream/lofi/stream", "Lofi", "Lofi 24/7", StationSource.Cliamp,
            "https://radio.cliamp.stream/lofi/tracks")], cliamp);

        var found = RadioDirectory.ParseRadioBrowser("""
            [{"name":" Jazz FM ","url":"http://a/x.pls","url_resolved":"http://a/stream","tags":"jazz,smooth jazz,lounge,extra","country":"UK","codec":"MP3","bitrate":128},
             {"name":"Dup","url_resolved":"http://a/stream"},
             {"name":"","url_resolved":"http://b/stream"}]
            """);
        var jazz = Assert.Single(found);
        Assert.Equal("Jazz FM", jazz.Name);
        Assert.Equal("http://a/stream", jazz.Url);
        Assert.Equal("jazz, smooth jazz, lounge", jazz.Genre);
        Assert.Equal("UK · MP3 · 128 kbps", jazz.Description);
        Assert.Equal(StationSource.RadioBrowser, jazz.Source);
    }

    [Fact]
    public void The_builtin_stations_are_cliamps_and_omarchys()
    {
        Assert.Equal(15, RadioStation.CliampStations.Count);
        Assert.All(RadioStation.CliampStations, s => Assert.StartsWith("https://radio.cliamp.stream/", s.Url));
        Assert.Contains(RadioStation.CliampStations, s => s.Name == "Omarchy");
        Assert.StartsWith("https://radio.omarchy.org/", RadioStation.OmarchyAnthem.Url);
    }

    [Fact]
    public void Saved_stations_round_trip_and_bad_ones_are_dropped()
    {
        var path = Path.Combine(_dir, "settings.json");
        new AppSettings { MyStations = [new RadioStation("Mine", "https://example.com/s"), new RadioStation("Bad", "ftp://x")] }.Save(path);
        var back = AppSettings.Load(path);
        Assert.Equal(["Mine"], back.MyStations.Select(s => s.Name));
    }

    private static float[] ReadAll(IAudioDecoder d)
    {
        var all = new List<float>();
        var buf = new float[4096];
        int n;
        while ((n = d.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return [.. all];
    }

    private static bool MakeMp3(string path)
    {
        var ffmpeg = FfmpegDecoder.Find("ffmpeg");
        if (ffmpeg is null) return false;
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-af", "volume=0.5", "-ac", "2", "-id3v2_version", "3", "-metadata", "title=Tagged", path })
            info.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(info)!;
        p.WaitForExit(30000);
        return p.ExitCode == 0;
    }

    /// <summary>Stereo silence, handed out slowly like a network.</summary>
    /// <summary>A connection that's open and says nothing: Read waits until it's closed.</summary>
    private sealed class SilentDecoder : IAudioDecoder
    {
        private readonly ManualResetEventSlim _closed = new();
        public int Channels => 2;
        public int SampleRate => 44100;
        public long? TotalFrames => null;
        public int Read(Span<float> buffer) { _closed.Wait(); return 0; }
        public void Seek(long frame) { }
        public void Dispose() => _closed.Set();
    }

    private sealed class SlowDecoder(int totalFrames, int delayMs) : IAudioDecoder
    {
        private int _left = totalFrames;
        public int Channels => 2;
        public int SampleRate => 44100;
        public long? TotalFrames => null;
        public int Read(Span<float> buffer)
        {
            if (delayMs > 0) Thread.Sleep(delayMs);
            var frames = Math.Min(_left, Math.Min(buffer.Length / 2, 2048));
            buffer[..(frames * 2)].Fill(0.1f);
            _left -= frames;
            return frames * 2;
        }
        public void Seek(long frame) => throw new NotSupportedException();
        public void Dispose() { }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
