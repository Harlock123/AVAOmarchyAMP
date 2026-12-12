using System.Net;
using System.Net.Http.Headers;
using OmarchyAmp.Audio;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class StationTracksTests
{
    [Fact]
    public void A_station_track_list_parses()
    {
        var tracks = RadioDirectory.ParseTracks("""
            {"station":"meditative","name":"Meditative","count":3,"tracks":[
              {"id":"a","title":"A Place I Call Home","artist":"Juhani Junkala","album":"JRPG Music Packs","url":"https://radio.cliamp.stream/meditative/tracks/a","plays":7250},
              {"id":"b","title":"Joth - Contemplation","artist":"Joth","url":"https://radio.cliamp.stream/meditative/tracks/b","plays":5777},
              {"id":"c","filename":"Someone - Untitled Piece.ogg","url":"https://radio.cliamp.stream/meditative/tracks/c"},
              {"id":"d","title":"No address"}]}
            """);
        Assert.Equal(3, tracks.Count);
        Assert.Equal("Juhani Junkala - A Place I Call Home", tracks[0].DisplayName);
        Assert.Equal("JRPG Music Packs", tracks[0].Album);
        Assert.Equal(7250, tracks[0].Plays);
        Assert.Equal("Joth - Contemplation", tracks[1].DisplayName); // the title already names the artist
        Assert.Equal("Someone - Untitled Piece", tracks[2].DisplayName); // no title: the file name
    }

    [Fact]
    public void Cliamp_stations_know_where_their_tracks_are()
    {
        Assert.Equal("https://radio.cliamp.stream/lofi/tracks", RadioStation.CliampTracksUrl("https://radio.cliamp.stream/lofi/stream"));
        Assert.Null(RadioStation.CliampTracksUrl("https://example.com/lofi/stream"));
        Assert.All(RadioStation.CliampStations, s => Assert.True(s.HasTracks));
        Assert.False(RadioStation.OmarchyAnthem.HasTracks);

        var parsed = RadioDirectory.ParseCliampStations("""
            {"stations":[{"name":"Lofi","stream":"https://radio.cliamp.stream/lofi/stream","tracks_url":"https://radio.cliamp.stream/lofi/tracks"},
                         {"name":"Old","stream":"https://radio.cliamp.stream/old/stream"}]}
            """);
        Assert.Equal("https://radio.cliamp.stream/lofi/tracks", parsed[0].TracksUrl);
        Assert.Equal("https://radio.cliamp.stream/old/tracks", parsed[1].TracksUrl); // derived when not given
    }

    [Fact]
    public void The_range_stream_reads_and_seeks_anywhere_in_a_remote_file()
    {
        var file = new byte[1_000_000];
        new Random(7).NextBytes(file);
        var server = new RangeServer(file);
        using var stream = new HttpRangeStream(new HttpClient(server), new Uri("https://example.com/song.ogg"), file.Length);

        Assert.Equal(file.Length, stream.Length);
        var buffer = new byte[5000];
        foreach (var at in new long[] { 0, 262_140, 999_000, 500_000, 3 })
        {
            stream.Position = at;
            var got = stream.ReadAtLeast(buffer, Math.Min(buffer.Length, (int)(file.Length - at)), throwOnEndOfStream: false);
            Assert.Equal(file.AsSpan((int)at, got).ToArray(), buffer.AsSpan(0, got).ToArray());
        }
        stream.Seek(0, SeekOrigin.End);
        Assert.Equal(0, stream.Read(buffer));
        Assert.True(server.Requests <= 8, $"{server.Requests} requests: blocks should be fetched once and kept");
    }

    [Fact]
    public async Task A_buffered_file_seeks_and_plays_on_from_there()
    {
        var inner = new CountingDecoder(totalFrames: 44100 * 4);
        using var buffered = new BufferedDecoder(inner, endless: false);
        Assert.False(buffered.IsLive);
        Assert.Equal(44100 * 4, buffered.TotalFrames);

        var buf = new float[2048];
        await ReadSome(buffered, buf);
        buffered.Seek(44100 * 3);
        var first = await ReadSome(buffered, buf);
        Assert.Equal(44100 * 3, first); // the frame number of the first sample after the seek

        // Seeking back after reaching the end still works.
        while (!buffered.EndOfStream || buffered.BufferedSeconds > 0) { if (buffered.Read(buf) == 0) await Task.Delay(5, TestContext.Current.CancellationToken); }
        buffered.Seek(1000);
        Assert.Equal(1000, await ReadSome(buffered, buf));
    }

    /// <summary>Reads until something arrives; returns the first sample (a frame number, for <see cref="CountingDecoder"/>).</summary>
    private static async Task<float> ReadSome(BufferedDecoder d, float[] buf)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (d.Read(buf) > 0) return buf[0];
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException();
    }

    /// <summary>Mono audio whose every sample is its own frame number, so seeks can be checked.</summary>
    private sealed class CountingDecoder(int totalFrames) : IAudioDecoder
    {
        private long _pos;
        public int Channels => 1;
        public int SampleRate => 44100;
        public long? TotalFrames => totalFrames;
        public int Read(Span<float> buffer)
        {
            var n = (int)Math.Min(buffer.Length, totalFrames - _pos);
            for (var i = 0; i < n; i++) buffer[i] = _pos + i;
            _pos += n;
            return n;
        }
        public void Seek(long frame) => _pos = frame;
        public void Dispose() { }
    }

    /// <summary>A web server in a box: answers range requests from a byte array.</summary>
    private sealed class RangeServer(byte[] file) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var range = request.Headers.Range!.Ranges.Single();
            var from = range.From!.Value;
            var to = Math.Min(range.To!.Value, file.Length - 1);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(file, (int)from, (int)(to - from + 1)),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
            return Task.FromResult(response);
        }
    }
}
