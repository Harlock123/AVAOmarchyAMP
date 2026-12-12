using System.Numerics;

namespace OmarchyAmp.Core;

/// <summary>An equalizer setting: on/off, preamp, and one gain per band (dB), as saved and shown.</summary>
public sealed record EqualizerSettings(bool Enabled, double PreampDb, IReadOnlyList<double> GainsDb, string Preset)
{
    public static EqualizerSettings Flat { get; } = new(true, 0, new double[Equalizer.BandCount], "Flat");

    /// <summary>True when processing would change nothing, so the audio can pass through untouched.</summary>
    public bool IsTransparent => !Enabled || (PreampDb == 0 && GainsDb.All(g => g == 0));

    /// <summary>The same setting with every value in range and exactly one gain per band.</summary>
    public EqualizerSettings Clamped() => this with
    {
        PreampDb = Math.Clamp(PreampDb, -Equalizer.MaxDb, Equalizer.MaxDb),
        GainsDb = Enumerable.Range(0, Equalizer.BandCount)
            .Select(i => i < GainsDb.Count ? Math.Clamp(GainsDb[i], -Equalizer.MaxDb, Equalizer.MaxDb) : 0)
            .ToArray(),
    };
}

/// <summary>A named curve for the ten bands.</summary>
public sealed record EqualizerPreset(string Name, double[] GainsDb)
{
    public const string Custom = "Custom";

    public static IReadOnlyList<EqualizerPreset> All { get; } =
    [
        new("Flat",           [ 0,  0,  0,  0,  0,  0,  0,  0,  0,  0]),
        new("Rock",           [ 5,  3, -2, -3, -1,  2,  4,  5,  5,  5]),
        new("Pop",            [-1,  2,  4,  5,  3,  0, -1, -1, -1, -1]),
        new("Jazz",           [ 3,  2,  0,  1, -1, -1,  0,  1,  2,  3]),
        new("Classical",      [ 0,  0,  0,  0,  0,  0, -3, -4, -4, -5]),
        new("Dance",          [ 6,  5,  2,  0,  0, -2, -3, -3,  0,  0]),
        new("Electronic",     [ 5,  4,  1,  0, -2,  1,  1,  2,  4,  5]),
        new("Hip-Hop",        [ 6,  5,  2,  3, -1, -1,  1, -1,  2,  3]),
        new("Acoustic",       [ 3,  3,  2,  1,  2,  2,  3,  3,  2,  1]),
        new("Vocal",          [-2, -3, -2,  1,  4,  4,  3,  1,  0, -1]),
        new("Bass Boost",     [ 7,  6,  4,  2,  0,  0,  0,  0,  0,  0]),
        new("Treble Boost",   [ 0,  0,  0,  0,  0,  2,  4,  6,  7,  7]),
        new("Loudness",       [ 5,  3,  0,  0, -1,  0,  0,  2,  4,  5]),
        new("Small Speakers", [ 4,  4,  3,  1,  0, -1,  0,  1,  2,  3]),
        new("Headphones",     [ 2,  4,  2, -1, -1,  1,  2,  3,  4,  4]),
    ];

    public static EqualizerPreset? Find(string name) =>
        All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The preset whose curve these gains are, or <see cref="Custom"/>.</summary>
    public static string NameFor(IReadOnlyList<double> gains) =>
        All.FirstOrDefault(p => p.GainsDb.Length == gains.Count && p.GainsDb.Zip(gains).All(z => Math.Abs(z.First - z.Second) < 0.05))?.Name ?? Custom;
}

/// <summary>
/// A ten-band graphic equalizer with Winamp's band centres: one peaking biquad (RBJ cookbook) per
/// band, a preamp, and a soft clipper so boosts saturate gently instead of cracking. Settings can
/// be changed from any thread; the audio thread picks them up at the start of its next block.
/// </summary>
public sealed class Equalizer
{
    public const int BandCount = 10;
    public const double MaxDb = 12;
    private const double Q = 1.1;

    public static IReadOnlyList<double> BandHz { get; } = [60, 170, 310, 600, 1000, 3000, 6000, 12000, 14000, 16000];
    public static IReadOnlyList<string> BandLabels { get; } = ["60", "170", "310", "600", "1k", "3k", "6k", "12k", "14k", "16k"];

    private EqualizerSettings _pending = EqualizerSettings.Flat;
    private EqualizerSettings? _applied;
    private int _sampleRate = 44100;
    private int _channels = 2;
    private Biquad[] _filters = [];
    private double[] _state = []; // per filter, per channel: z1, z2
    private float _preamp = 1;
    private bool _bypass = true;

    public EqualizerSettings Settings => Volatile.Read(ref _pending);

    /// <summary>Thread-safe: takes effect at the next <see cref="Process"/> call.</summary>
    public void Set(EqualizerSettings settings) => Volatile.Write(ref _pending, settings.Clamped());

    /// <summary>For a new stream format; clears the filters' memory.</summary>
    public void Configure(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = Math.Max(1, channels);
        _applied = null;
    }

    /// <summary>Clears the filters' memory (after a seek), so old audio doesn't ring into new.</summary>
    public void Reset() => Array.Clear(_state);

    /// <summary>Equalizes interleaved samples in place.</summary>
    public void Process(Span<float> samples)
    {
        var settings = Volatile.Read(ref _pending);
        if (!ReferenceEquals(settings, _applied)) Rebuild(settings);
        if (_bypass) return;

        var channels = _channels;
        var filters = _filters;
        var state = _state;
        for (var i = 0; i < samples.Length; i++)
        {
            var c = i % channels;
            double x = samples[i] * _preamp;
            for (var f = 0; f < filters.Length; f++)
            {
                ref readonly var q = ref filters[f];
                var s = (f * channels + c) * 2;
                // Transposed direct form II.
                var y = q.B0 * x + state[s];
                state[s] = q.B1 * x - q.A1 * y + state[s + 1];
                state[s + 1] = q.B2 * x - q.A2 * y;
                x = y;
            }
            samples[i] = SoftClip((float)x);
        }
    }

    private void Rebuild(EqualizerSettings settings)
    {
        var filters = new List<Biquad>(BandCount);
        if (settings.Enabled)
            for (var b = 0; b < BandCount; b++)
            {
                var gain = settings.GainsDb[b];
                // A band at or past Nyquist can't be built (and isn't audible at this rate anyway).
                if (gain != 0 && BandHz[b] < _sampleRate * 0.45) filters.Add(Biquad.Peaking(BandHz[b], gain, Q, _sampleRate));
            }
        var sameShape = _filters.Length == filters.Count && _state.Length == filters.Count * _channels * 2;
        _filters = [.. filters];
        if (!sameShape) _state = new double[_filters.Length * _channels * 2];
        _preamp = settings.Enabled ? (float)Math.Pow(10, settings.PreampDb / 20) : 1;
        _bypass = settings.IsTransparent;
        _applied = settings;
    }

    /// <summary>Unchanged below 0.9; above it, eases towards ±1 instead of hard clipping.</summary>
    internal static float SoftClip(float x)
    {
        const float knee = 0.9f;
        var a = Math.Abs(x);
        if (a <= knee) return x;
        var over = (a - knee) / (1 - knee);
        return Math.Sign(x) * (knee + (1 - knee) * MathF.Tanh(over));
    }

    /// <summary>The setting's overall gain at a frequency (dB), for drawing its curve.</summary>
    public static double ResponseDb(EqualizerSettings settings, double hz, int sampleRate = 44100)
    {
        if (!settings.Enabled) return 0;
        var db = settings.PreampDb;
        for (var b = 0; b < BandCount; b++)
        {
            var gain = settings.GainsDb[b];
            if (gain == 0 || BandHz[b] >= sampleRate * 0.45) continue;
            db += Biquad.Peaking(BandHz[b], gain, Q, sampleRate).ResponseDb(hz, sampleRate);
        }
        return db;
    }

    private readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
    {
        public static Biquad Peaking(double hz, double gainDb, double q, int sampleRate)
        {
            var a = Math.Pow(10, gainDb / 40);
            var w0 = 2 * Math.PI * hz / sampleRate;
            var alpha = Math.Sin(w0) / (2 * q);
            var cos = Math.Cos(w0);
            var a0 = 1 + alpha / a;
            return new Biquad((1 + alpha * a) / a0, -2 * cos / a0, (1 - alpha * a) / a0, -2 * cos / a0, (1 - alpha / a) / a0);
        }

        public double ResponseDb(double hz, int sampleRate)
        {
            var z1 = Complex.FromPolarCoordinates(1, -2 * Math.PI * hz / sampleRate);
            var z2 = z1 * z1;
            var h = (B0 + B1 * z1 + B2 * z2) / (1 + A1 * z1 + A2 * z2);
            return 20 * Math.Log10(h.Magnitude);
        }
    }
}
