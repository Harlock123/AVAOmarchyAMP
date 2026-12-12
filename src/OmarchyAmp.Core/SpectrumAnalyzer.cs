namespace OmarchyAmp.Core;

/// <summary>
/// Turns the most recent mono samples into a row of log-spaced frequency bands (0..1) with
/// Winamp-style motion: bars jump up, fall back smoothly, and leave peak caps that drop slowly.
/// Call <see cref="Update"/> once per frame; silence (or no samples) lets everything settle to zero.
/// </summary>
public sealed class SpectrumAnalyzer
{
    public const int FftSize = 2048;

    private readonly Fft _fft = new(FftSize);
    private readonly double[] _re = new double[FftSize];
    private readonly double[] _im = new double[FftSize];
    private readonly double[] _window = new double[FftSize];
    private readonly int[] _bandEdges;

    public SpectrumAnalyzer(int bandCount = 32, double minHz = 40, double maxHz = 16000, int sampleRate = 44100)
    {
        BandCount = bandCount;
        SampleRate = sampleRate;
        Levels = new float[bandCount];
        Peaks = new float[bandCount];
        for (var i = 0; i < FftSize; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)); // Hann
        _bandEdges = BandEdges(bandCount, minHz, maxHz, sampleRate);
    }

    public int BandCount { get; }
    public int SampleRate { get; }

    /// <summary>The bars, 0..1.</summary>
    public float[] Levels { get; }

    /// <summary>The peak caps above the bars, 0..1.</summary>
    public float[] Peaks { get; }

    /// <summary>The loudest band level shown at full height (dBFS) and the floor below which bars vanish.</summary>
    public double TopDb { get; set; } = -6;
    public double FloorDb { get; set; } = -66;

    /// <summary>How fast bars fall and peak caps drop, in full heights per second.</summary>
    public float FallRate { get; set; } = 2.2f;
    public float PeakFallRate { get; set; } = 0.6f;

    /// <summary>
    /// Analyses <paramref name="samples"/> (mono, the newest <see cref="FftSize"/> or fewer;
    /// empty for silence) and advances the animation by <paramref name="elapsedSeconds"/>.
    /// </summary>
    public void Update(ReadOnlySpan<float> samples, double elapsedSeconds)
    {
        var dt = (float)Math.Clamp(elapsedSeconds, 0, 0.25);
        Span<float> target = stackalloc float[BandCount];
        if (samples.Length > 0) Analyse(samples, target);

        for (var b = 0; b < BandCount; b++)
        {
            Levels[b] = target[b] >= Levels[b] ? target[b] : Math.Max(target[b], Levels[b] - FallRate * dt);
            Peaks[b] = Levels[b] >= Peaks[b] ? Levels[b] : Math.Max(Levels[b], Peaks[b] - PeakFallRate * dt);
        }
    }

    private void Analyse(ReadOnlySpan<float> samples, Span<float> target)
    {
        var n = Math.Min(samples.Length, FftSize);
        var offset = FftSize - n; // right-align a short block; the front stays silent
        Array.Clear(_re);
        Array.Clear(_im);
        for (var i = 0; i < n; i++) _re[offset + i] = samples[samples.Length - n + i] * _window[offset + i];
        _fft.Transform(_re, _im);

        // Hann window halves the amplitude; a full-scale sine reads 0 dBFS after this scaling.
        const double scale = 4.0 / FftSize;
        for (var b = 0; b < BandCount; b++)
        {
            double max = 0;
            for (var bin = _bandEdges[b]; bin < _bandEdges[b + 1]; bin++)
            {
                var mag = Math.Sqrt(_re[bin] * _re[bin] + _im[bin] * _im[bin]) * scale;
                if (mag > max) max = mag;
            }
            var db = 20 * Math.Log10(max + 1e-12);
            target[b] = (float)Math.Clamp((db - FloorDb) / (TopDb - FloorDb), 0, 1);
        }
    }

    /// <summary>FFT bin edges for log-spaced bands; every band covers at least one bin.</summary>
    internal static int[] BandEdges(int bandCount, double minHz, double maxHz, int sampleRate)
    {
        var binHz = (double)sampleRate / FftSize;
        var maxBin = FftSize / 2;
        var edges = new int[bandCount + 1];
        for (var b = 0; b <= bandCount; b++)
        {
            var hz = minHz * Math.Pow(maxHz / minHz, (double)b / bandCount);
            edges[b] = Math.Clamp((int)Math.Round(hz / binHz), 1, maxBin);
        }
        for (var b = 1; b <= bandCount; b++)
            if (edges[b] <= edges[b - 1]) edges[b] = Math.Min(edges[b - 1] + 1, maxBin);
        return edges;
    }

    /// <summary>The centre frequency of a band, for labels and tests.</summary>
    public double BandCentreHz(int band)
    {
        var binHz = (double)SampleRate / FftSize;
        return (_bandEdges[band] + _bandEdges[band + 1]) / 2.0 * binHz;
    }
}
