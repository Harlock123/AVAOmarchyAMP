namespace OmarchyAmp.Core;

/// <summary>
/// Changes playback speed without changing pitch, by WSOLA (waveform-similarity overlap-add):
/// the output is built from 40 ms Hann-windowed grains laid down every 20 ms, each taken from
/// the input at the speed-scaled position, nudged by up to ±12 ms to where it best continues the
/// previous grain, so the waveform joins up instead of warbling. At 1× it's an exact pass-through.
/// Streaming: feed blocks of interleaved samples in; get what's ready out.
/// </summary>
public sealed class TimeStretcher
{
    public const double MinSpeed = 0.25;
    public const double MaxSpeed = 2.0;

    private readonly int _channels;
    private readonly int _window;    // grain length (frames)
    private readonly int _hop;       // output hop = window / 2
    private readonly int _tolerance; // search range either side (frames)
    private readonly float[] _hann;

    private float[] _in = new float[1 << 16]; // interleaved input not yet consumed
    private int _inFrames;
    private long _inOrigin;                    // absolute input frame of _in[0]
    private float[] _acc;                      // overlap-add accumulator (window frames, interleaved)
    private double _nominal;                   // absolute input frame where the next grain should start
    private long _previous = -1;               // where the last grain was taken from
    private double _speed = 1;

    public TimeStretcher(int sampleRate, int channels)
    {
        _channels = Math.Max(1, channels);
        _window = Math.Max(64, (int)(sampleRate * 0.040) & ~1);
        _hop = _window / 2;
        _tolerance = (int)(sampleRate * 0.012);
        _hann = new float[_window];
        for (var i = 0; i < _window; i++) _hann[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / _window)); // periodic: halves sum to 1
        _acc = new float[_window * _channels];
    }

    /// <summary>0.25 to 2. Changing it mid-stream is seamless; going to or from exactly 1 restarts the grain chain.</summary>
    public double Speed
    {
        get => _speed;
        set
        {
            var v = Math.Clamp(value, MinSpeed, MaxSpeed);
            if ((v == 1) != (_speed == 1)) Reset();
            _speed = v;
        }
    }

    public bool IsBypassed => _speed == 1;

    /// <summary>Forgets buffered audio (after a seek or a new track).</summary>
    public void Reset()
    {
        _inFrames = 0;
        _inOrigin = 0;
        _nominal = 0;
        _previous = -1;
        Array.Clear(_acc);
    }

    /// <summary>
    /// Takes <paramref name="input"/> (interleaved, whole frames) and appends the stretched output
    /// to <paramref name="output"/>. At 1× the input is copied straight through.
    /// </summary>
    public void Process(ReadOnlySpan<float> input, List<float> output)
    {
        if (IsBypassed)
        {
            foreach (var s in input) output.Add(s);
            return;
        }
        Append(input);

        while (true)
        {
            var target = (long)Math.Round(_nominal);
            // The grain may start anywhere in target ± tolerance and needs a whole window after it.
            if (target + _tolerance + _window > _inOrigin + _inFrames) break;

            var start = _previous < 0 ? target : BestStart(target);
            OverlapAdd(start - _inOrigin, output);
            _previous = start;
            _nominal += _hop * _speed;
            Discard();
        }
    }

    private void Append(ReadOnlySpan<float> input)
    {
        var frames = input.Length / _channels;
        var need = (_inFrames + frames) * _channels;
        if (need > _in.Length) Array.Resize(ref _in, Math.Max(need, _in.Length * 2));
        input[..(frames * _channels)].CopyTo(_in.AsSpan(_inFrames * _channels));
        _inFrames += frames;
    }

    /// <summary>
    /// Where near <paramref name="target"/> a grain best continues the last one: the offset whose
    /// first half-window most resembles what naturally followed the previous grain (cross-correlation
    /// on a mono mix, every other sample, which is plenty to line up the waveform).
    /// </summary>
    private long BestStart(long target)
    {
        var natural = _previous + _hop - _inOrigin; // the continuation of the last grain
        var lo = Math.Max(target - _tolerance, _inOrigin) - _inOrigin;
        var hi = target + _tolerance - _inOrigin;
        var length = _hop;
        double best = double.NegativeInfinity;
        var bestStart = target - _inOrigin;
        for (var s = lo; s <= hi; s += 2)
        {
            double dot = 0, energy = 1e-9;
            for (var i = 0; i < length; i += 2)
            {
                var a = Mono(s + i);
                dot += a * Mono(natural + i);
                energy += a * a;
            }
            var score = dot / Math.Sqrt(energy);
            if (score > best) { best = score; bestStart = s; }
        }
        return bestStart + _inOrigin;
    }

    private float Mono(long frame)
    {
        var o = (int)frame * _channels;
        if (_channels == 1) return _in[o];
        float sum = 0;
        for (var c = 0; c < _channels; c++) sum += _in[o + c];
        return sum / _channels;
    }

    /// <summary>Adds a windowed grain to the accumulator and hands out the first hop, which is now complete.</summary>
    private void OverlapAdd(long from, List<float> output)
    {
        var ch = _channels;
        var src = (int)from * ch;
        for (var i = 0; i < _window; i++)
        {
            var w = _hann[i];
            for (var c = 0; c < ch; c++) _acc[i * ch + c] += _in[src + i * ch + c] * w;
        }
        for (var i = 0; i < _hop * ch; i++) output.Add(_acc[i]);
        // Slide the accumulator along by one hop.
        Array.Copy(_acc, _hop * ch, _acc, 0, (_window - _hop) * ch);
        Array.Clear(_acc, (_window - _hop) * ch, _hop * ch);
    }

    /// <summary>Drops input no future grain can reach.</summary>
    private void Discard()
    {
        var keepFrom = Math.Min((long)_nominal - _tolerance, _previous + _hop);
        var drop = (int)Math.Clamp(keepFrom - _inOrigin, 0, _inFrames);
        if (drop < 4096) return; // compact in batches
        Array.Copy(_in, drop * _channels, _in, 0, (_inFrames - drop) * _channels);
        _inFrames -= drop;
        _inOrigin += drop;
    }
}
