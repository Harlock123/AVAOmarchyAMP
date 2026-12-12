using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class FftTests
{
    [Fact]
    public void A_sine_lands_in_its_bin()
    {
        const int n = 1024, bin = 37;
        var fft = new Fft(n);
        var re = new double[n];
        var im = new double[n];
        for (var i = 0; i < n; i++) re[i] = Math.Sin(2 * Math.PI * bin * i / n);
        fft.Transform(re, im);
        var mags = Enumerable.Range(0, n / 2).Select(k => Math.Sqrt(re[k] * re[k] + im[k] * im[k])).ToArray();
        Assert.Equal(bin, Array.IndexOf(mags, mags.Max()));
        Assert.Equal(n / 2.0, mags[bin], 6);
    }

    [Fact]
    public void Rejects_sizes_that_are_not_powers_of_two() => Assert.Throws<ArgumentException>(() => new Fft(1000));
}
