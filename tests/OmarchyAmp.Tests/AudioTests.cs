using OmarchyAmp.Audio;

namespace OmarchyAmp.Tests;

public class AudioTests
{
    private static MemoryStream Wav16(short[] samples, int channels, int rate)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + samples.Length * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate);
        w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("LIST"u8); w.Write(4); w.Write("INFO"u8); // an extra chunk to skip
        w.Write("data"u8); w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Wav_reads_seeks_and_reports_length()
    {
        short[] pcm = [0, 16384, -16384, 32767, 100, 200];
        using var d = new WavDecoder(Wav16(pcm, 2, 22050));
        Assert.Equal(2, d.Channels);
        Assert.Equal(22050, d.SampleRate);
        Assert.Equal(3, d.TotalFrames);

        var buf = new float[16];
        Assert.Equal(6, d.Read(buf));
        Assert.Equal(0.5f, buf[1], 3);
        Assert.Equal(0, d.Read(buf));

        d.Seek(2);
        Assert.Equal(2, d.Read(buf));
        Assert.Equal(100 / 32768f, buf[0], 5);
    }

    [Fact]
    public void The_tap_returns_what_is_playing_not_what_was_decoded_last()
    {
        var tap = new SampleTap(1024);
        tap.Reset(0);
        tap.Write(Enumerable.Range(0, 100).SelectMany(i => new[] { (float)i, (float)i }).ToArray(), 2);
        var dest = new float[4];
        Assert.Equal(4, tap.Read(50, dest));
        Assert.Equal([46f, 47f, 48f, 49f], dest);

        // Before anything was recorded: zeros up front.
        Assert.Equal(2, tap.Read(2, dest));
        Assert.Equal([0f, 0f, 0f, 1f], dest);
    }

    [Fact]
    public void The_tap_keeps_left_and_right_apart_for_the_meters()
    {
        var tap = new SampleTap(1024);
        float[] left = new float[2], right = new float[2];
        tap.Write([1, 10, 2, 20, 3, 30], 2);
        Assert.Equal(2, tap.Read(3, left, right));
        Assert.Equal([2f, 3f], left);
        Assert.Equal([20f, 30f], right);

        tap.Write([5, 6], 1); // mono: both the same
        Assert.Equal(2, tap.Read(5, left, right));
        Assert.Equal([5f, 6f], left);
        Assert.Equal(left, right);
    }
}
