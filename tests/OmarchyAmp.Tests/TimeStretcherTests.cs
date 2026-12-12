using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class TimeStretcherTests
{
    private const int Rate = 44100;

    private static float[] Sine(double hz, double seconds, int channels = 2)
    {
        var frames = (int)(Rate * seconds);
        var s = new float[frames * channels];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++) s[i * channels + c] = (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / Rate));
        return s;
    }

    /// <summary>Runs the input through in uneven blocks, as the player does.</summary>
    private static float[] Stretch(float[] input, double speed, int channels = 2)
    {
        var ts = new TimeStretcher(Rate, channels) { Speed = speed };
        var output = new List<float>();
        var pos = 0;
        var block = 1000;
        while (pos < input.Length)
        {
            var n = Math.Min(block * channels, input.Length - pos);
            ts.Process(input.AsSpan(pos, n), output);
            pos += n;
            block = block == 1000 ? 3001 : 1000;
        }
        return [.. output];
    }

    /// <summary>The loudest frequency, by FFT of the left channel's middle.</summary>
    private static double PeakHz(float[] interleaved, int channels = 2)
    {
        const int n = 8192;
        var fft = new Fft(n);
        var re = new double[n];
        var im = new double[n];
        var start = interleaved.Length / channels / 2 - n / 2;
        for (var i = 0; i < n; i++) re[i] = interleaved[(start + i) * channels] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
        fft.Transform(re, im);
        var best = 1;
        for (var k = 1; k < n / 2; k++) if (re[k] * re[k] + im[k] * im[k] > re[best] * re[best] + im[best] * im[best]) best = k;
        return best * (double)Rate / n;
    }

    [Fact]
    public void One_times_is_an_exact_pass_through()
    {
        var input = Sine(440, 0.5);
        Assert.Equal(input, Stretch(input, 1.0));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Speed_changes_length_but_not_pitch(double speed)
    {
        var input = Sine(440, 4);
        var output = Stretch(input, speed);
        var expected = input.Length / speed;
        Assert.InRange(output.Length, expected * 0.97, expected * 1.01);
        Assert.InRange(PeakHz(output), 430, 450);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.5)]
    public void The_joins_are_smooth(double speed)
    {
        // A 0.5-amplitude 440 Hz sine moves at most ~0.031 per sample; a bad splice jumps far more.
        var output = Stretch(Sine(440, 2), speed);
        var skip = 2 * Rate / 10; // past the fade-in of the first grain
        var worst = 0f;
        for (var i = skip + 2; i < output.Length - 2; i += 2) worst = Math.Max(worst, Math.Abs(output[i] - output[i - 2]));
        Assert.True(worst < 0.06f, $"largest step {worst}");
    }

    [Fact]
    public void Speed_is_clamped_and_reset_clears_state()
    {
        var ts = new TimeStretcher(Rate, 2) { Speed = 5 };
        Assert.Equal(TimeStretcher.MaxSpeed, ts.Speed);
        ts.Speed = 0.1;
        Assert.Equal(TimeStretcher.MinSpeed, ts.Speed);
        var output = new List<float>();
        ts.Process(Sine(440, 0.5), output);
        ts.Reset();
        output.Clear();
        ts.Process(new float[200], output); // too little to make a grain from scratch
        Assert.Empty(output);
    }
}
