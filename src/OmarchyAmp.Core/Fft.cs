namespace OmarchyAmp.Core;

/// <summary>In-place iterative radix-2 FFT. Small and allocation-free once constructed.</summary>
public sealed class Fft
{
    private readonly int _size;
    private readonly int[] _bitReverse;
    private readonly double[] _cos;
    private readonly double[] _sin;

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0) throw new ArgumentException("FFT size must be a power of two.", nameof(size));
        _size = size;
        var bits = (int)Math.Log2(size);
        _bitReverse = new int[size];
        for (var i = 0; i < size; i++)
        {
            var r = 0;
            for (var b = 0; b < bits; b++) r |= ((i >> b) & 1) << (bits - 1 - b);
            _bitReverse[i] = r;
        }
        _cos = new double[size / 2];
        _sin = new double[size / 2];
        for (var i = 0; i < size / 2; i++)
        {
            _cos[i] = Math.Cos(-2 * Math.PI * i / size);
            _sin[i] = Math.Sin(-2 * Math.PI * i / size);
        }
    }

    public int Size => _size;

    /// <summary>Transforms <paramref name="re"/>/<paramref name="im"/> (each <see cref="Size"/> long) in place.</summary>
    public void Transform(Span<double> re, Span<double> im)
    {
        if (re.Length != _size || im.Length != _size) throw new ArgumentException("Buffers must match the FFT size.");
        for (var i = 0; i < _size; i++)
        {
            var j = _bitReverse[i];
            if (j <= i) continue;
            (re[i], re[j]) = (re[j], re[i]);
            (im[i], im[j]) = (im[j], im[i]);
        }
        for (var len = 2; len <= _size; len <<= 1)
        {
            var half = len / 2;
            var step = _size / len;
            for (var start = 0; start < _size; start += len)
            {
                for (var k = 0; k < half; k++)
                {
                    var wr = _cos[k * step];
                    var wi = _sin[k * step];
                    var a = start + k;
                    var b = a + half;
                    var tr = re[b] * wr - im[b] * wi;
                    var ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
