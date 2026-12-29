using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Visuals;

namespace OmarchyAmp.Tests;

/// <summary>Records what a visualizer draws, and checks it all lands inside the strip.</summary>
internal sealed class RecordingCanvas(double width, double height) : ICanvas
{
    public int Marks { get; private set; }
    public HashSet<Ink> Inks { get; } = [];
    public List<string> Outside { get; } = [];

    private void Mark(string what, Ink ink, double alpha, params double[] values)
    {
        if (values.Any(v => !double.IsFinite(v)) || !double.IsFinite(alpha)) Outside.Add($"{what} not finite: {string.Join(", ", values)}");
        if (alpha <= 0.01) return;
        Marks++;
        Inks.Add(ink);
    }

    private void Inside(string what, double x, double y, double slack = 3)
    {
        if (x < -slack || y < -slack || x > width + slack || y > height + slack) Outside.Add($"{what} at {x:0.#}, {y:0.#}");
    }

    public void Rect(double x, double y, double w, double h, Ink ink, double alpha = 1)
    {
        Mark("rect", ink, alpha, x, y, w, h);
        Inside("rect", x, y);
        Inside("rect end", x + w, y + h);
    }

    public void Line(double x1, double y1, double x2, double y2, double thickness, Ink ink, double alpha = 1)
    {
        Mark("line", ink, alpha, x1, y1, x2, y2, thickness);
        Inside("line", x1, y1);
        Inside("line end", x2, y2);
    }

    public void Polyline(ReadOnlySpan<double> xy, double thickness, Ink ink, double alpha = 1)
    {
        Mark("polyline", ink, alpha, xy.ToArray());
        for (var i = 0; i + 1 < xy.Length; i += 2) Inside("polyline", xy[i], xy[i + 1]);
    }

    // Rings may spread past the strip (they're clipped); only their centres must be inside.
    public void Ellipse(double cx, double cy, double rx, double ry, double thickness, Ink ink, double alpha = 1)
    {
        Mark("ellipse", ink, alpha, cx, cy, rx, ry, thickness);
        Inside("ellipse", cx, cy);
    }
}

public class VisualsTests
{
    private const double W = 392, H = 64;
    public static TheoryData<string> Names => new(Enum.GetNames<VisualizerMode>().Except(["Bars", "Scope", "Off"]));

    /// <summary>Music with a kick every half second: loud bass on the beat, a fuller spectrum between.</summary>
    private static VisualFrame Music(int frame)
    {
        var t = frame / 60.0;
        var kick = t % 0.5 < 0.08;
        var levels = Enumerable.Range(0, 32).Select(i => (float)Math.Clamp((kick && i < 6 ? 0.95 : 0.25) + 0.3 * Math.Sin(t * 3 + i * 0.4) * (1 - i / 40.0), 0, 1)).ToArray();
        var wave = Enumerable.Range(0, 512).Select(i => (float)(0.5 * Math.Sin(i * 0.1 + t * 20))).ToArray();
        return new VisualFrame(levels, levels.ToArray(), wave, 1 / 60.0, W, H);
    }

    private static VisualFrame Silence() => new(new float[32], new float[32], new float[512], 1 / 60.0, W, H);

    private static Visualizer Make(string name) => Visualizer.Create(name) ?? throw new ArgumentException(name);

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_visualizer_draws_music_inside_the_strip(string name)
    {
        var visual = Make(name);
        var marks = 0;
        RecordingCanvas? last = null;
        for (var frame = 0; frame < 180; frame++) // three seconds, six beats
        {
            last = new RecordingCanvas(W, H);
            visual.Draw(last, Music(frame));
            Assert.Empty(last.Outside);
            marks += last.Marks;
        }
        Assert.True(marks > 180, $"{name} drew {marks} marks in 3 s of music");
        Assert.True(last!.Marks > 0, $"{name} drew nothing in the last frame");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_visualizer_survives_odd_sizes_and_input(string name)
    {
        var visual = Make(name);
        foreach (var (w, h) in new[] { (0.0, 0.0), (1.0, 1.0), (7.0, 3.0), (2000.0, 64.0), (392.0, 64.0) })
        {
            var canvas = new RecordingCanvas(w, h);
            visual.Draw(canvas, new VisualFrame([], [], [], 0, w, h));
            visual.Draw(canvas, new VisualFrame([2f, -1f, 0.5f], [1f], [1f], 5, w, h)); // a long pause, out-of-range levels
            visual.Draw(canvas, Music(3) with { Width = w, Height = h });
            Assert.DoesNotContain(canvas.Outside, o => o.Contains("not finite"));
        }
    }

    [Fact]
    public void Quiet_visualizers_settle_in_silence()
    {
        // After music stops, these fade to (almost) nothing; Nightrider sweeps and the others keep a frame.
        foreach (var name in new[] { "Mirror", "Columns", "Flame", "Matrix", "Fireworks" })
        {
            var visual = Make(name);
            for (var frame = 0; frame < 120; frame++) visual.Draw(new RecordingCanvas(W, H), Music(frame));
            var canvas = new RecordingCanvas(W, H);
            for (var frame = 0; frame < 600; frame++)
            {
                canvas = new RecordingCanvas(W, H);
                visual.Draw(canvas, Silence());
            }
            Assert.True(canvas.Marks < 40, $"{name} still drew {canvas.Marks} marks after 10 s of silence");
        }
    }

    [Fact]
    public void The_beat_is_found_on_the_kicks_only()
    {
        var beats = new BeatDetector();
        var found = Enumerable.Range(0, 300).Where(frame => beats.Update(Music(frame))).Select(f => f / 60.0).ToList();
        Assert.Equal(9, found.Count); // a kick every 0.5 s for 5 s; the first only sets the level // a kick every 0.5 s for 5 s, the first maybe not
        Assert.All(found, t => Assert.True(t % 0.5 < 0.1, $"a beat at {t:0.00} s, between kicks"));
        var quiet = new BeatDetector();
        Assert.DoesNotContain(Enumerable.Range(0, 300), _ => quiet.Update(Silence()));
    }

    /// <summary>Real sound through the analyzer: a kick at 112 a minute over a bass note that never stops.</summary>
    [Theory]
    [InlineData(0, 0.6, 14)]
    [InlineData(0.22, 0.6, 14)]
    [InlineData(0.4, 0.6, 14)] // was 0: the bass alone kept the average too high
    [InlineData(0.4, 0, 0)] // no kick, no beat
    public void Beats_are_found_over_a_steady_bass(double bass, double kick, int expected)
    {
        const double beat = 60 / 112.0;
        var analyzer = new SpectrumAnalyzer();
        var beats = new BeatDetector();
        var samples = new float[SpectrumAnalyzer.FftSize];
        var found = 0;
        for (var frame = 3; frame < (1 + 14 * beat) * 60; frame++)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var t = frame / 60.0 + (double)(i - samples.Length) / 44100;
                var into = (t + beat) % beat;
                samples[i] = (float)(bass * Math.Sin(2 * Math.PI * 110 * t)
                                     + kick * Math.Sin(2 * Math.PI * (50 + 120 * Math.Exp(-into * 30)) * into) * Math.Exp(-into * 9));
            }
            analyzer.Update(samples, 1 / 60.0);
            if (beats.Update(new VisualFrame(analyzer.Levels, analyzer.Peaks, samples, 1 / 60.0, W, H)) && frame > 60) found++;
        }
        Assert.InRange(found, expected == 0 ? 0 : expected - 1, expected == 0 ? 0 : expected + 1);
    }

    [Fact]
    public void The_heart_monitor_beats_with_the_music_and_flatlines_in_silence()
    {
        Assert.Equal(1, Enumerable.Range(0, 360).Select(i => HeartbeatVisual.Ecg(i / 1000.0)).Max(), 2);
        Assert.Equal(0, HeartbeatVisual.Ecg(0.5));
    }

    [Fact]
    public void Visualizer_modes_cycle_through_all_and_describe_themselves()
    {
        var mode = VisualizerMode.Bars;
        var seen = new List<VisualizerMode>();
        do
        {
            seen.Add(mode);
            mode = VisualizerModes.Next(mode);
        } while (mode != VisualizerMode.Bars);
        Assert.Equal(Enum.GetValues<VisualizerMode>(), seen);
        Assert.Equal(VisualizerMode.Off, seen[^1]);
        Assert.All(seen, m => Assert.False(string.IsNullOrWhiteSpace(VisualizerModes.Describe(m))));
        Assert.All(seen.Except([VisualizerMode.Bars, VisualizerMode.Scope, VisualizerMode.Off]), m => Assert.NotNull(Visualizer.Create(m.ToString())));
    }

    [Theory]
    [InlineData(400, 64, 1)] // the player's strip, as ever
    [InlineData(1800, 64, 1)]
    [InlineData(1920, 1080, 4.65)]
    [InlineData(3840, 2160, 9.3)]
    public void Large_windows_magnify_the_drawing(double width, double height, double scale) =>
        Assert.Equal(scale, SpectrumView.ScaleFor(width, height), 0.01);

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_visualizer_draws_a_full_screen_without_too_many_marks(string name)
    {
        // A full screen, as SpectrumView magnifies it, and a tall tile.
        foreach (var (w, h) in new[] { (413.0, 232.0), (255.0, 376.0) })
        {
            var visual = Make(name);
            var most = 0;
            for (var frame = 0; frame < 240; frame++)
            {
                var canvas = new RecordingCanvas(w, h);
                visual.Draw(canvas, Music(frame) with { Width = w, Height = h, Left = 0.3, Right = 0.2 });
                // Retro's sun and Pulse's spokes reach past the edges of these shapes; the control clips them.
                if (name is not ("Retro" or "Pulse")) Assert.Empty(canvas.Outside);
                Assert.DoesNotContain(canvas.Outside, o => o.Contains("not finite"));
                most = Math.Max(most, canvas.Marks);
            }
            Assert.True(most is > 0 and < 8000, $"{name} drew {most} marks at {w} x {h}");
        }
    }

    [Fact]
    public void A_meter_reads_like_a_real_one()
    {
        Assert.Equal(1, MetersVisual.Deflection(Math.Pow(10, -9 / 20.0)), 3); // +3 VU, the end of the scale
        Assert.Equal(0.708, MetersVisual.Deflection(Math.Pow(10, -12 / 20.0)), 3); // 0 VU
        Assert.Equal(0, MetersVisual.Deflection(0), 3);
        Assert.True(MetersVisual.Deflection(1) < 1.1); // full scale rests on the pin
    }
}
