using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public class NightriderTests
{
    private const int Columns = 41, Rows = 16;
    private static readonly int Mid = Columns / 2;

    private static int[] Drawn(Nightrider n) => Enumerable.Range(0, Columns).Where(c => n.Heights[c] >= 0).ToArray();

    [Fact]
    public void Silence_leaves_the_centre_spine_until_the_idle_sweep_starts()
    {
        var n = new Nightrider();
        n.Update(new float[32], 0.1, Columns, Rows);
        Assert.False(n.Idle);
        Assert.Equal([Mid], Drawn(n));
        Assert.Equal(0, n.Heights[Mid]); // one block on the centre line
        for (var i = 0; i < 3; i++) n.Update(new float[32], 0.1, Columns, Rows);
        Assert.True(n.Idle);
        // Every second column from the centre, the full width, the glow brightest (and tallest) where it is.
        Assert.All(Drawn(n), c => Assert.Equal(0, Math.Abs(c - Mid) % 2));
        Assert.Equal(Enumerable.Range(0, Columns).Count(c => Math.Abs(c - Mid) % 2 == 0), Drawn(n).Length);
        var hottest = Drawn(n).MaxBy(c => n.Heights[c]);
        Assert.Equal(Nightrider.Colors - 1, n.Heat[hottest]);
    }

    [Fact]
    public void The_sweep_is_paced_by_time_not_frames()
    {
        static int Glow(int frames, double each)
        {
            var n = new Nightrider();
            for (var i = 0; i < 4; i++) n.Update(new float[32], 0.1, Columns, Rows); // idle, 0.1 s into the sweep
            for (var i = 0; i < frames; i++) n.Update(new float[32], each, Columns, Rows);
            return Enumerable.Range(0, Columns).Where(c => n.Heights[c] >= 0).MaxBy(c => n.Heights[c]);
        }
        Assert.Equal(Glow(10, 0.03), Glow(30, 0.01)); // the same 0.3 s, at 33 or 100 fps
        Assert.True(Glow(10, 0.03) > Glow(0, 0.03)); // and it moved right
    }

    [Fact]
    public void Loud_bands_open_it_from_the_centre_hot_in_the_middle()
    {
        var n = new Nightrider();
        var quiet = new float[32];
        quiet[0] = 0.25f;
        n.Update(quiet, 1 / 60.0, Columns, Rows);
        var narrow = Drawn(n);
        Assert.Contains(Mid, narrow);
        Assert.All(narrow, c => Assert.InRange(Math.Abs(c - Mid), 0, 5)); // a quarter of half the width

        var loud = Enumerable.Repeat(0.9f, 32).ToArray();
        n.Update(loud, 1 / 60.0, Columns, Rows);
        var wide = Drawn(n);
        Assert.True(wide.Length > narrow.Length);
        Assert.Equal(wide.Reverse().Select(c => Columns - 1 - c), wide); // symmetric
        Assert.Equal(Nightrider.Colors - 1, n.Heat[Mid]);
        Assert.Equal(0, n.Heat[wide[0]]);
        Assert.Equal((int)(0.9 * Rows / 2 * 0.9), n.Heights[Mid]);
        Assert.False(n.Idle);
    }

    [Fact]
    public void Sound_wakes_it_at_once()
    {
        var n = new Nightrider();
        for (var i = 0; i < 5; i++) n.Update(new float[32], 0.1, Columns, Rows);
        Assert.True(n.Idle);
        n.Update(Enumerable.Repeat(0.5f, 32).ToArray(), 1 / 60.0, Columns, Rows);
        Assert.False(n.Idle);
    }

    [Fact]
    public void Tiny_or_empty_inputs_are_safe()
    {
        var n = new Nightrider();
        n.Update([], 0.1, 1, 1);
        n.Update([1f], 0.1, 0, 0);
        n.Update([2f, -1f], 5, 3, 2);
        Assert.All(n.Heights, h => Assert.InRange(h, -1, 1));
    }
}
