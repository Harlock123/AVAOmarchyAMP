using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class SpectrumAnalyzerTests
{
    private static float[] Sine(double hz, float amplitude = 0.5f, int rate = 44100) =>
        Enumerable.Range(0, SpectrumAnalyzer.FftSize).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    [Fact]
    public void A_tone_lights_the_band_it_falls_in()
    {
        var analyzer = new SpectrumAnalyzer();
        analyzer.Update(Sine(1000), 1 / 60.0);
        var loudest = Array.IndexOf(analyzer.Levels, analyzer.Levels.Max());
        var centre = analyzer.BandCentreHz(loudest);
        Assert.InRange(centre, 700, 1400);
        Assert.True(analyzer.Levels[loudest] > 0.5f);
        Assert.True(analyzer.Levels[0] < 0.2f, "a 1 kHz tone shouldn't light the bass");
    }

    [Fact]
    public void Bars_fall_and_peaks_linger_after_the_sound_stops()
    {
        var analyzer = new SpectrumAnalyzer();
        analyzer.Update(Sine(1000), 1 / 60.0);
        var band = Array.IndexOf(analyzer.Levels, analyzer.Levels.Max());
        var start = analyzer.Levels[band];

        analyzer.Update(ReadOnlySpan<float>.Empty, 0.1);
        Assert.True(analyzer.Levels[band] < start);
        Assert.True(analyzer.Peaks[band] > analyzer.Levels[band]);

        for (var i = 0; i < 120; i++) analyzer.Update(ReadOnlySpan<float>.Empty, 1 / 30.0);
        Assert.Equal(0f, analyzer.Levels[band]);
        Assert.Equal(0f, analyzer.Peaks[band]);
    }

    [Fact]
    public void Every_band_covers_at_least_one_bin()
    {
        var edges = SpectrumAnalyzer.BandEdges(64, 20, 20000, 44100);
        for (var b = 0; b < 64; b++) Assert.True(edges[b + 1] > edges[b]);
    }
}
