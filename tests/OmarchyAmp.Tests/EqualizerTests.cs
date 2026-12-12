using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class EqualizerTests
{
    private static float[] StereoSine(double hz, float amplitude, int frames, int rate = 44100)
    {
        var s = new float[frames * 2];
        for (var i = 0; i < frames; i++) s[2 * i] = s[2 * i + 1] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate));
        return s;
    }

    /// <summary>RMS of the second half (after the filters have settled), in dB relative to the input's.</summary>
    private static double GainDb(Equalizer eq, double hz, float amplitude = 0.05f, int rate = 44100)
    {
        eq.Configure(rate, 2);
        var input = StereoSine(hz, amplitude, rate / 2, rate);
        var output = (float[])input.Clone();
        eq.Process(output);
        double Rms(float[] x) => Math.Sqrt(x.Skip(x.Length / 2).Average(v => (double)v * v));
        return 20 * Math.Log10(Rms(output) / Rms(input));
    }

    private static EqualizerSettings With(int band, double db, double preamp = 0, bool enabled = true)
    {
        var gains = new double[Equalizer.BandCount];
        if (band >= 0) gains[band] = db;
        return new EqualizerSettings(enabled, preamp, gains, EqualizerPreset.Custom);
    }

    [Fact]
    public void Flat_and_off_leave_the_audio_untouched()
    {
        var input = StereoSine(440, 0.99f, 4096);
        foreach (var settings in new[] { EqualizerSettings.Flat, With(4, 12, enabled: false) })
        {
            var eq = new Equalizer();
            eq.Configure(44100, 2);
            eq.Set(settings);
            var output = (float[])input.Clone();
            eq.Process(output);
            Assert.Equal(input, output);
        }
    }

    [Fact]
    public void A_boosted_band_raises_its_own_frequency_and_not_others()
    {
        var eq = new Equalizer();
        eq.Set(With(4, 9)); // 1 kHz
        Assert.InRange(GainDb(eq, 1000), 8.5, 9.5);
        Assert.InRange(GainDb(eq, 60), -0.5, 0.5);
        Assert.InRange(GainDb(eq, 12000), -0.5, 0.5);
    }

    [Fact]
    public void A_cut_lowers_and_the_preamp_shifts_everything()
    {
        var eq = new Equalizer();
        eq.Set(With(0, -12)); // 60 Hz
        Assert.InRange(GainDb(eq, 60), -12.5, -11.5);
        eq.Set(With(-1, 0, preamp: -6));
        Assert.InRange(GainDb(eq, 3000), -6.1, -5.9);
    }

    [Fact]
    public void The_drawn_curve_matches_what_the_filter_does()
    {
        var settings = With(6, 6); // 6 kHz
        Assert.InRange(Equalizer.ResponseDb(settings, 6000), 5.9, 6.1);
        var eq = new Equalizer();
        eq.Set(settings);
        Assert.InRange(GainDb(eq, 6000) - Equalizer.ResponseDb(settings, 6000), -0.2, 0.2);
    }

    [Fact]
    public void Bands_beyond_nyquist_are_skipped_at_low_sample_rates()
    {
        var eq = new Equalizer();
        eq.Set(With(9, 12)); // 16 kHz, above 22.05 kHz audio's Nyquist
        var gain = GainDb(eq, 1000, rate: 22050);
        Assert.False(double.IsNaN(gain));
        Assert.InRange(gain, -0.1, 0.1);
    }

    [Fact]
    public void Loud_boosts_saturate_softly_below_full_scale()
    {
        var eq = new Equalizer();
        eq.Configure(44100, 2);
        eq.Set(With(0, 12, preamp: 6));
        var samples = StereoSine(60, 0.9f, 8192);
        eq.Process(samples);
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
        Assert.True(Equalizer.SoftClip(0.5f) == 0.5f);
        Assert.True(Equalizer.SoftClip(0.95f) < 0.95f && Equalizer.SoftClip(0.95f) > Equalizer.SoftClip(0.92f));
    }

    [Fact]
    public void Presets_are_recognised_and_edits_make_them_custom()
    {
        var rock = EqualizerPreset.Find("rock")!;
        Assert.Equal("Rock", EqualizerPreset.NameFor(rock.GainsDb));
        var edited = (double[])rock.GainsDb.Clone();
        edited[3] += 1;
        Assert.Equal(EqualizerPreset.Custom, EqualizerPreset.NameFor(edited));
        Assert.All(EqualizerPreset.All, p => Assert.Equal(Equalizer.BandCount, p.GainsDb.Length));
    }

    [Fact]
    public void Out_of_range_settings_are_clamped()
    {
        var s = new EqualizerSettings(true, 40, [30, -30], "x").Clamped();
        Assert.Equal(Equalizer.MaxDb, s.PreampDb);
        Assert.Equal(Equalizer.BandCount, s.GainsDb.Count);
        Assert.Equal(-Equalizer.MaxDb, s.GainsDb[1]);
    }
}
