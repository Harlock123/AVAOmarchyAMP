namespace OmarchyAmp.Core.Visuals;

/// <summary>What the 1.2 visualizers share: a size too small to draw in, and drawing cut off at the edges.</summary>
public abstract class SceneVisual : Visualizer
{
    public sealed override void Draw(ICanvas c, VisualFrame f)
    {
        if (f.Width < 8 || f.Height < 8) return;
        Draw(c, f, Step(f));
    }

    protected abstract void Draw(ICanvas c, VisualFrame f, double dt);

    protected double Between(double from, double to) => from + Random.NextDouble() * (to - from);

    /// <summary>The waveform at a fraction of its length, averaged over a few samples, -1 to 1.</summary>
    protected static double WaveAt(VisualFrame f, double t)
    {
        if (f.Wave.Length == 0) return 0;
        var at = (int)(Math.Clamp(t, 0, 1) * (f.Wave.Length - 1));
        double sum = 0;
        var n = 0;
        for (var i = at; i < at + 6 && i < f.Wave.Length; i++, n++) sum += f.Wave[i];
        return Math.Clamp(sum / n, -1, 1);
    }

    /// <summary>A polyline, only the parts of it inside the frame.</summary>
    protected static void Path(ICanvas c, VisualFrame f, ReadOnlySpan<double> xy, double thickness, Ink ink, double alpha = 1)
    {
        var run = new double[xy.Length + 4];
        var n = 0;
        for (var i = 0; i + 3 < xy.Length; i += 2)
        {
            double x0 = xy[i], y0 = xy[i + 1], x1 = xy[i + 2], y1 = xy[i + 3];
            double from = 0, to = 1;
            var inside = Cut(-(x1 - x0), x0, ref from, ref to) && Cut(x1 - x0, f.Width - x0, ref from, ref to)
                         && Cut(-(y1 - y0), y0, ref from, ref to) && Cut(y1 - y0, f.Height - y0, ref from, ref to);
            if (!inside || from > 0) Flush();
            if (!inside) continue;
            if (n == 0) Add(x0 + (x1 - x0) * from, y0 + (y1 - y0) * from);
            Add(x0 + (x1 - x0) * to, y0 + (y1 - y0) * to);
            if (to < 1) Flush();
        }
        Flush();

        void Add(double x, double y) { run[n++] = x; run[n++] = y; }
        void Flush()
        {
            if (n >= 4) c.Polyline(run.AsSpan(0, n), thickness, ink, alpha);
            n = 0;
        }
        // Liang-Barsky: narrows from..to to the part on the inner side of one edge.
        static bool Cut(double p, double q, ref double from, ref double to)
        {
            if (p == 0) return q >= 0;
            var r = q / p;
            if (p < 0) { if (r > to) return false; from = Math.Max(from, r); }
            else { if (r < from) return false; to = Math.Min(to, r); }
            return true;
        }
    }
}

/// <summary>The spectrum of the last while: a row of bands taken at a steady rate, whatever the frame rate.</summary>
internal sealed class SpectrumHistory(double rate, int capacity)
{
    private readonly List<float[]> _rows = [];

    /// <summary>How far on the way to the next row, 0 to 1, for scrolling smoothly.</summary>
    public double Fraction { get; private set; }

    public void Update(VisualFrame f, double dt)
    {
        Fraction += dt * rate;
        while (Fraction >= 1)
        {
            Fraction--;
            _rows.Add((float[])f.Levels.Clone());
            if (_rows.Count > capacity) _rows.RemoveAt(0);
        }
    }

    /// <summary>The bands <paramref name="age"/> rows ago (0 is the newest); null before the music began.</summary>
    public float[]? Row(int age) => age >= 0 && age < _rows.Count ? _rows[^(age + 1)] : null;
}

/// <summary>Flying through stars, faster with the music, with a jump to warp on a hard beat.</summary>
public sealed class StarfieldVisual : SceneVisual
{
    private readonly BeatDetector _beats = new();
    private readonly List<(double X, double Y, double Z, Ink Ink)> _stars = [];
    private double _warp;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        var count = (int)Math.Clamp(f.Width * f.Height / 200, 60, 420);
        while (_stars.Count < count) _stars.Add(Star(Between(0.1, 1)));
        if (_stars.Count > count) _stars.RemoveRange(count, _stars.Count - count);

        if (_beats.Update(f)) _warp = Math.Max(_warp, _beats.Strength);
        _warp = Math.Max(0, _warp - dt * 1.8);
        var speed = 0.06 + f.Energy * 0.7 + _warp * 1.1;
        double cx = f.Width / 2, cy = f.Height / 2;
        for (var i = 0; i < _stars.Count; i++)
        {
            var s = _stars[i];
            s.Z -= speed * dt;
            var x = cx + s.X / Math.Max(s.Z, 0.01) * cx * 0.5;
            var y = cy + s.Y / Math.Max(s.Z, 0.01) * cy * 0.5;
            if (s.Z <= 0.02 || x < 0 || y < 0 || x > f.Width || y > f.Height) { _stars[i] = Star(1); continue; }
            _stars[i] = s;
            var near = 1 - s.Z;
            var tail = s.Z + speed * (0.025 + 0.12 * _warp); // where it was: a streak at warp, a dot otherwise
            c.Line(cx + s.X / tail * cx * 0.5, cy + s.Y / tail * cy * 0.5, x, y, 1 + near * 1.8, s.Ink, 0.3 + near * 0.7);
            c.Rect(x - 0.5, y - 0.5, 1 + near * 1.5, 1 + near * 1.5, s.Ink, 0.4 + near * 0.6);
        }
    }

    private (double, double, double, Ink) Star(double z) =>
        (Between(-1, 1), Between(-1, 1), z, Random.Next(6) switch { 0 => Ink.Low, 1 => Ink.Mid, _ => Ink.Peak });
}

/// <summary>The last few seconds as a heat map: time from left to right, bass at the bottom, treble at the top.</summary>
public sealed class SpectrogramVisual : SceneVisual
{
    private const double Cell = 3;
    private readonly SpectrumHistory _history = new(30, 1400);

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _history.Update(f, dt);
        var columns = (int)(f.Width / Cell) + 1;
        var rows = Math.Clamp((int)(f.Height / Cell), 2, 64);
        var rowHeight = f.Height / rows;
        var shift = _history.Fraction * Cell;
        for (var r = 0; r < rows; r++)
        {
            var y = f.Height - (r + 1) * rowHeight;
            // Neighbours of the same shade are one rectangle.
            int shade = 0, since = 0;
            for (var age = 0; age <= columns; age++)
            {
                var next = age < columns && _history.Row(age) is { } bands ? Shade(VisualFrame.Sample(bands, (double)r / (rows - 1))) : 0;
                if (next == shade) continue;
                if (shade > 0) Paint(since, age, shade, y);
                shade = next;
                since = age;
            }
            if (shade > 0) Paint(since, columns, shade, y);
        }

        void Paint(int from, int to, int shade, double y)
        {
            var right = Math.Min(f.Width, f.Width - from * Cell - shift + Cell);
            var left = Math.Max(0, f.Width - to * Cell - shift + Cell);
            var (ink, alpha) = Look(shade);
            c.Rect(left, y, right - left, rowHeight, ink, alpha);
        }
    }

    /// <summary>0 (nothing) to 10 (as loud as it gets).</summary>
    private static int Shade(double level) => level < 0.08 ? 0 : (int)Math.Min(10, 1 + level * 10);

    private static (Ink, double) Look(int shade) => shade switch
    {
        <= 4 => (Ink.Low, 0.12 + shade * 0.14),
        <= 6 => (Ink.Mid, 0.5 + (shade - 4) * 0.2),
        <= 8 => (Ink.High, 0.6 + (shade - 6) * 0.2),
        _ => (Ink.Peak, 0.8 + (shade - 9) * 0.2),
    };
}

/// <summary>The spectrum as ridges rolling towards you, near ones hiding those behind.</summary>
public sealed class TerrainVisual : SceneVisual
{
    private const double StepX = 3;
    private readonly SpectrumHistory _history = new(11, 40);

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _history.Update(f, dt);
        var rows = Math.Clamp((int)(f.Height / 6), 8, 30);
        var count = (int)(f.Width / StepX) + 1;
        var skyline = new double[count]; // the highest ridge so far at each step across, from the front
        Array.Fill(skyline, f.Height);
        var points = new double[count * 2 + 2];

        for (var row = 0; row < rows; row++)
        {
            // Row 0 is the nearest and oldest; a new ridge comes in at the back.
            var bands = _history.Row(rows - 1 - row);
            var depth = Math.Clamp((row + 1 - _history.Fraction) / rows, 0, 1);
            var ground = f.Height - 1 - f.Height * 0.62 * (1 - Math.Pow(1 - depth, 1.6));
            var half = f.Width / 2 * (1 - 0.4 * depth);
            var peak = f.Height * 0.42 * (1 - 0.45 * depth);
            double loudest = 0;
            if (bands is not null) foreach (var b in bands) loudest = Math.Max(loudest, b);
            var ink = Heat(loudest * 0.95);
            var alpha = 0.25 + 0.75 * (1 - depth);

            var n = 0;
            for (var i = 0; i < count; i++)
            {
                var x = i * StepX;
                var across = (x - f.Width / 2) / half; // -1 to 1 along the ridge
                var y = double.MaxValue;
                if (Math.Abs(across) <= 1)
                {
                    var level = bands is null ? 0 : VisualFrame.Sample(bands, Math.Abs(across)); // bass in the middle
                    // Rough ground, and slopes that come down to nothing at both ends.
                    var rough = 0.72 + 0.28 * Math.Sin(across * 41 + across * across * 23);
                    y = Math.Max(0, ground - level * rough * Math.Cos(across * Math.PI / 2) * peak);
                }
                if (y <= skyline[i])
                {
                    points[n++] = x;
                    points[n++] = y;
                    skyline[i] = y;
                }
                else Flush();
            }
            Flush();

            void Flush()
            {
                if (n >= 4) c.Polyline(points.AsSpan(0, n), 1.2, ink, alpha);
                n = 0;
            }
        }
    }
}

/// <summary>Rings rushing past, each bent into the shape of the sound when it set out.</summary>
public sealed class TunnelVisual : SceneVisual
{
    private const int Points = 72;
    private readonly List<(double Size, double Turn, double Bass, double[] Shape)> _rings = [];
    private double _next, _turn, _time;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _time += dt;
        _turn += dt * (0.25 + f.Energy);
        var speed = 0.55 + f.Energy * 1.6;
        _next -= dt * speed;
        if (_next <= 0)
        {
            _next = 0.11;
            var shape = new double[Points / 2 + 1];
            // Half of it, mirrored when drawn, so the ring closes.
            for (var i = 0; i < shape.Length; i++) shape[i] = WaveAt(f, (double)i / shape.Length);
            _rings.Add((0.03, _turn, f.Bass, shape));
        }
        var xy = new double[(Points + 1) * 2];
        for (var i = _rings.Count - 1; i >= 0; i--)
        {
            var ring = _rings[i];
            ring.Size *= 1 + dt * speed * 1.9; // nearer is faster
            if (ring.Size > 1.7) { _rings.RemoveAt(i); continue; }
            _rings[i] = ring;
            // The far end sways; the near end stays put.
            var far = Math.Max(0, 1 - ring.Size);
            var cx = f.Width / 2 * (1 + 0.22 * far * Math.Sin(_time * 0.7));
            var cy = f.Height / 2 * (1 + 0.22 * far * Math.Cos(_time * 0.9));
            for (var p = 0; p <= Points; p++)
            {
                var at = p % Points;
                var angle = Math.PI * 2 * at / Points + ring.Turn;
                var r = ring.Size * (1 + 0.45 * ring.Shape[Math.Min(at, Points - at)]);
                xy[p * 2] = cx + Math.Cos(angle) * r * f.Width / 2;
                xy[p * 2 + 1] = cy + Math.Sin(angle) * r * f.Height / 2;
            }
            Path(c, f, xy, 0.8 + ring.Size * 1.8, Heat(ring.Bass), Math.Clamp(0.2 + ring.Size, 0, 1));
        }
    }
}

/// <summary>
/// Two analogue VU meters, left and right. The scale and the needle's swing are a real one's: linear in
/// voltage, about 0.3 s to settle with a touch of overshoot, 0 VU at -12 dBFS, red above.
/// </summary>
public sealed class MetersVisual : SceneVisual
{
    private static readonly double[] Marks = [-20, -10, -7, -5, -3, -1, 0, 1, 2, 3];
    private const double Sweep = 0.85; // radians either side of upright
    private readonly double[] _at = new double[2], _speed = new double[2], _lamp = new double[2];

    /// <summary>Where along the scale (0 to 1) a loudness (RMS, 1 = full scale) points; +3 VU is the end.</summary>
    public static double Deflection(double rms) => Along(20 * Math.Log10(Math.Max(rms, 1e-6)) + 12);

    private static double Along(double vu) => Math.Pow(10, (Math.Min(vu, 3.5) - 3) / 20);

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        var stacked = f.Height > f.Width;
        for (var i = 0; i < 2; i++)
        {
            var target = Deflection(i == 0 ? f.Left : f.Right);
            for (var step = 0; step < 4; step++) // small steps, so the spring is steady at any frame rate
            {
                _speed[i] += (240 * (target - _at[i]) - 24 * _speed[i]) * dt / 4;
                _at[i] = Math.Clamp(_at[i] + _speed[i] * dt / 4, 0, 1.06);
            }
            _lamp[i] = _at[i] > Along(0) ? 1 : Math.Max(0, _lamp[i] - dt * 3);
            var w = stacked ? f.Width : f.Width / 2;
            var h = stacked ? f.Height / 2 : f.Height;
            Meter(c, stacked ? 0 : i * w, stacked ? i * h : 0, w, h, i);
        }
    }

    private void Meter(ICanvas c, double left, double top, double w, double h, int side)
    {
        const double edge = 2;
        double x0 = left + edge, y0 = top + edge, x1 = left + w - edge, y1 = top + h - edge;
        c.Rect(x0, y0, x1 - x0, y1 - y0, Ink.Muted, 0.13);
        c.Polyline([x0, y0, x1, y0, x1, y1, x0, y1, x0, y0], 1, Ink.Muted, 0.7);

        // The needle turns about a point at the bottom; a wide face stretches the arc.
        var cx = (x0 + x1) / 2;
        var cy = y1 - 3;
        var ry = (cy - y0) * 0.8;
        var rx = Math.Min((x1 - x0) * 0.43 / Math.Sin(Sweep), ry * 1.9);
        ry = Math.Min(ry, rx * 1.1);
        (double X, double Y) At(double along, double reach)
        {
            var angle = (along * 2 - 1) * Sweep;
            return (cx + Math.Sin(angle) * rx * reach, cy - Math.Cos(angle) * ry * reach);
        }
        void Arc(double from, double to, double thickness, Ink ink)
        {
            Span<double> xy = stackalloc double[42];
            for (var i = 0; i <= 20; i++) (xy[i * 2], xy[i * 2 + 1]) = At(from + (to - from) * i / 20, 1);
            c.Polyline(xy, thickness, ink);
        }
        var zero = Along(0);
        Arc(0, zero, 1, Ink.Low);
        Arc(zero, 1, 2.5, Ink.High);
        foreach (var vu in Marks)
        {
            var (ax, ay) = At(Along(vu), 1);
            var (bx, by) = At(Along(vu), vu is -20 or -10 or 0 or 3 ? 1.14 : 1.08);
            c.Line(ax, ay, bx, by, 1, vu >= 0 ? Ink.High : Ink.Low);
        }

        // L or R, and the lamp that lights in the red.
        var size = Math.Clamp(h * 0.09, 5, 14);
        double lx = x0 + 5, ly = y1 - 5 - size;
        if (side == 0) c.Polyline([lx, ly, lx, ly + size, lx + size * 0.6, ly + size], 1.2, Ink.Peak, 0.8);
        else
            c.Polyline([lx, ly + size, lx, ly, lx + size * 0.6, ly, lx + size * 0.6, ly + size / 2, lx, ly + size / 2, lx + size * 0.6, ly + size], 1.2, Ink.Peak, 0.8);
        c.Ellipse(x1 - 5 - size / 2, y1 - 5 - size / 2, size / 2, size / 2, 0, Ink.High, 0.15 + 0.85 * _lamp[side]);

        var (nx, ny) = At(_at[side], 1.04);
        c.Line(cx, cy, nx, ny, 1.4, Ink.Peak);
        c.Ellipse(cx, cy, 3, 3, 0, Ink.Mid);
    }
}

/// <summary>Turning flowers whose petals are the spectrum and the waveform, mirrored; a wide strip gets a row of them.</summary>
public sealed class KaleidoscopeVisual : SceneVisual
{
    private const int Petals = 8, Half = 10;
    private readonly double[] _spectrum = new double[Half + 1], _wave = new double[Half + 1];
    private double _turn;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _turn += dt * (0.15 + f.Energy * 0.9);
        var ease = Math.Min(1, dt * 9);
        for (var i = 0; i <= Half; i++)
        {
            var t = (double)i / Half;
            _spectrum[i] += (f.LevelAt(t) - _spectrum[i]) * ease;
            _wave[i] += (Math.Abs(WaveAt(f, t)) - _wave[i]) * ease;
        }
        var flowers = Math.Max(1, (int)Math.Round(f.Width / f.Height / 1.9));
        var room = f.Width / flowers;
        var radius = Math.Min(room, f.Height) / 2 - 1;
        // A single flower opens out into the space at its sides.
        var wide = Math.Min(1.5, room / 2 / radius);
        for (var i = 0; i < flowers; i++)
        {
            var cx = (i + 0.5) * room;
            var turn = i % 2 == 0 ? _turn : -_turn;
            Flower(c, f, cx, radius, wide, turn, _spectrum, 0.25, 0.75, Ink.Low, 1.4);
            Flower(c, f, cx, radius * 0.8, wide, -turn * 1.3, _wave, 0.2, 1.3, Ink.Mid, 1.2);
            Flower(c, f, cx, radius * 0.5, wide, turn * 1.9, _spectrum, 0.15, 0.85, Ink.High, 1.2);
            c.Ellipse(cx, f.Height / 2, radius * 0.1 * (1 + f.Bass), radius * 0.1 * (1 + f.Bass), 0, Ink.Peak, 0.5 + 0.5 * f.Bass);
        }
    }

    private static void Flower(ICanvas c, VisualFrame f, double cx, double radius, double wide, double turn, double[] shape, double hub, double reach, Ink ink, double thickness)
    {
        const int points = Petals * Half * 2;
        Span<double> xy = stackalloc double[(points + 1) * 2];
        for (var p = 0; p <= points; p++)
        {
            var within = p % (Half * 2);
            var i = within <= Half ? within : Half * 2 - within; // each petal and its mirror image
            var angle = Math.PI * 2 * p / points + turn;
            var r = radius * Math.Min(1, hub + reach * shape[Half - i]);
            xy[p * 2] = cx + Math.Cos(angle) * r * wide;
            xy[p * 2 + 1] = f.Height / 2 + Math.Sin(angle) * r;
        }
        Path(c, f, xy, thickness, ink);
        // Spokes along the petals' middles tie the layers together.
        for (var k = 0; k < Petals; k++)
        {
            var p = (k * 2 + 1) * Half;
            c.Line(cx, f.Height / 2, Math.Clamp(xy[p * 2], 0, f.Width), Math.Clamp(xy[p * 2 + 1], 0, f.Height), 0.8, ink, 0.3);
        }
    }
}

/// <summary>The demoscene plasma: slow waves of colour through each other, swelling with the bass.</summary>
public sealed class PlasmaVisual : SceneVisual
{
    private const double Cell = 5;
    private double _time = 10, _swell;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _time += dt * (0.5 + f.Energy * 2);
        _swell += (f.Bass - _swell) * Math.Min(1, dt * 8);
        var cols = (int)(f.Width / Cell);
        var rows = (int)(f.Height / Cell);
        double cellW = f.Width / cols, cellH = f.Height / rows;
        double ox = cols / 2.0 + Math.Sin(_time * 0.4) * cols * 0.3, oy = rows / 2.0 + Math.Cos(_time * 0.5) * rows * 0.3;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
        {
            var away = Math.Sqrt((x - ox) * (x - ox) + (y - oy) * (y - oy));
            var v = Math.Sin(x * 0.13 + _time) + Math.Sin(y * 0.19 - _time * 0.8) + Math.Sin((x + y) * 0.09 + _time * 0.6) + Math.Sin(away * 0.24 - _time * 1.4);
            var heat = 0.5 + v / 7 + (_swell - 0.35) * 0.45;
            if (heat < 0.12) continue;
            // Each colour comes up from dim as the last one gives way.
            var (ink, alpha) = heat < 0.45 ? (Ink.Low, (heat - 0.05) / 0.4)
                : heat < 0.68 ? (Ink.Mid, 0.55 + (heat - 0.45) / 0.5)
                : heat < 0.9 ? (Ink.High, 0.6 + (heat - 0.68) / 0.55)
                : (Ink.Peak, 0.9);
            c.Rect(x * cellW, y * cellH, cellW - 1, cellH - 1, ink, Math.Min(1, alpha));
        }
    }
}

/// <summary>Wax rising, sinking and running together; the bass warms it.</summary>
public sealed class LavaVisual : SceneVisual
{
    private const double Cell = 3;
    private readonly List<(double Slot, double Phase, double Pace, double Size)> _blobs = [];
    private double _warmth, _sway;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _warmth += (f.Bass - _warmth) * Math.Min(1, dt * 5);
        _sway += dt * 0.5;
        var count = (int)Math.Clamp(f.Width / f.Height * 4 + 2, 5, 18);
        while (_blobs.Count < count) _blobs.Add((Random.NextDouble(), Between(0, Math.PI * 2), Between(0.5, 1.2), Between(0.1, 0.2)));

        Span<(double X, double Y, double Pull)> wax = stackalloc (double, double, double)[count];
        for (var i = 0; i < count; i++)
        {
            var b = _blobs[i];
            b.Phase += dt * b.Pace * (0.35 + f.Energy * 1.4);
            _blobs[i] = b;
            var r = Math.Min(f.Height, f.Width) * b.Size * (0.95 + 0.6 * _warmth);
            // Spread along the width, each in its own stretch of it.
            var x = f.Width * ((i + 0.2 + 0.6 * b.Slot) / count + 0.03 * Math.Sin(_sway * b.Pace + i));
            wax[i] = (x, f.Height * (0.5 - 0.46 * Math.Cos(b.Phase)), r * r);
        }

        int cols = (int)Math.Ceiling(f.Width / Cell), rows = (int)Math.Ceiling(f.Height / Cell);
        for (var y = 0; y < rows; y++)
        {
            int shade = 0, since = 0;
            for (var x = 0; x <= cols; x++)
            {
                var next = 0;
                if (x < cols)
                {
                    double px = (x + 0.5) * Cell, py = (y + 0.5) * Cell, field = 0;
                    foreach (var (bx, by, pull) in wax) {
                        // Falling off fast, so that blobs join only where they meet.
                        var near = pull / ((px - bx) * (px - bx) + (py - by) * (py - by) + 1);
                        field += near * near;
                    }
                    next = field < 0.6 ? 0 : field < 1 ? 1 : field < 3 ? 2 : field < 14 ? 3 : 4;
                }
                if (next == shade) continue;
                if (shade > 0)
                {
                    var (ink, alpha) = shade switch { 1 => (Ink.High, 0.35), 2 => (Ink.High, 1.0), 3 => (Ink.Mid, 1.0), _ => (Ink.Peak, 1.0) };
                    // Solid rows overlap a little, so no seams show when magnified.
                    c.Rect(since * Cell, y * Cell, (x - since) * Cell, shade == 1 ? Cell : Cell + 0.4, ink, alpha);
                }
                shade = next;
                since = x;
            }
        }
    }
}

/// <summary>A city at night: each building is a stretch of the spectrum, its windows lighting from the ground up.</summary>
public sealed class SkylineVisual : SceneVisual
{
    private const double PitchX = 4, PitchY = 5;
    private readonly BeatDetector _beats = new();
    private readonly List<(double X, int Across, double Tall, int Seed)> _buildings = [];
    private double _laidOut = -1, _beacon, _time;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        _time += dt;
        if (_beats.Update(f)) _beacon = 1;
        _beacon = Math.Max(0, _beacon - dt * 2.5);
        if (_laidOut != f.Width) LayOut(f.Width);

        for (var i = 0; i < 40; i++) // stars, always in the same places
        {
            double x = i * 0.618034 % 1 * f.Width, y = i * 0.381966 % 1 * f.Height * 0.6;
            c.Rect(x, y, 1, 1, Ink.Peak, 0.25 + 0.25 * Math.Sin(_time * 1.5 + i * 2));
        }
        var moon = f.Height * 0.09;
        c.Ellipse(f.Width * 0.86, f.Height * 0.17, moon, moon, 0, Ink.Peak, 0.75);

        for (var i = 0; i < _buildings.Count; i++)
        {
            var (x, across, tall, seed) = _buildings[i];
            var floors = Math.Max(1, (int)((f.Height * tall - 3) / PitchY));
            var width = across * PitchX + 2;
            var height = floors * PitchY + 3;
            var top = f.Height - height;
            c.Rect(x, top, width, height, Ink.Muted, 0.28);
            c.Line(x, top, x + width, top, 1, Ink.Muted, 0.8);
            var level = f.LevelAt(_buildings.Count == 1 ? 0 : (double)i / (_buildings.Count - 1));
            var lit = level * floors;
            for (var floor = 0; floor < floors; floor++)
            {
                var on = Math.Clamp(lit - floor, 0, 1);
                if (on < 0.05) break;
                for (var w = 0; w < across; w++)
                {
                    var hash = Hash(seed, floor * 31 + w);
                    if (hash % 5 == 0) continue; // someone's out
                    c.Rect(x + 2 + w * PitchX, f.Height - (floor + 1) * PitchY, 2, 3, floor > floors * 0.8 ? Ink.High : hash % 7 == 1 ? Ink.Low : Ink.Mid, on * (0.65 + hash % 4 * 0.11));
                }
            }
            if (tall > 0.72) // a mast with a beacon, flashing on the beat
            {
                c.Line(x + width / 2, top, x + width / 2, top - f.Height * 0.06, 1, Ink.Muted, 0.9);
                c.Ellipse(x + width / 2, top - f.Height * 0.06, 1.6, 1.6, 0, Ink.High, 0.25 + 0.75 * _beacon);
            }
        }
    }

    private void LayOut(double width)
    {
        _laidOut = width;
        _buildings.Clear();
        var random = new Random(1986); // the same city at any one size
        for (var x = 1.0; ;)
        {
            var across = random.Next(3, 8);
            if (x + across * PitchX + 2 > width) break;
            _buildings.Add((x, across, 0.35 + random.NextDouble() * 0.5, random.Next(1 << 20)));
            x += across * PitchX + 3;
        }
    }

    private static int Hash(int seed, int n)
    {
        var h = (uint)(seed * 73856093) ^ (uint)(n * 19349663);
        h = (h ^ (h >> 13)) * 1274126177;
        return (int)((h ^ (h >> 16)) & 0x7fffffff);
    }
}

/// <summary>A swirling cloud; the bass blows it outwards and it drifts back.</summary>
public sealed class ParticlesVisual : SceneVisual
{
    private readonly BeatDetector _beats = new();
    private readonly List<(double Angle, double Home, double R, double V, double Pace)> _cloud = [];

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        var count = (int)Math.Clamp(f.Width * f.Height / 130, 120, 650);
        while (_cloud.Count < count)
        {
            var home = 0.08 + 0.62 * Math.Sqrt(Random.NextDouble());
            _cloud.Add((Between(0, Math.PI * 2), home, home, 0, Between(0.6, 1.4)));
        }
        if (_cloud.Count > count) _cloud.RemoveRange(count, _cloud.Count - count);

        var kick = _beats.Update(f) ? _beats.Strength : 0;
        double rx = f.Width / 2 - 2, ry = f.Height / 2 - 2;
        for (var i = 0; i < _cloud.Count; i++)
        {
            var p = _cloud[i];
            if (kick > 0) p.V += kick * Between(0.5, 2.2);
            p.V += (14 * (p.Home * (0.75 + f.Energy * 0.7) - p.R) - 3.2 * p.V) * dt;
            p.R = Math.Clamp(p.R + p.V * dt, 0.01, 1);
            var turn = (0.25 + f.Energy * 1.8) * p.Pace / (0.35 + p.R);
            p.Angle = (p.Angle + turn * dt) % (Math.PI * 2);
            _cloud[i] = p;
            var fast = Math.Clamp(Math.Abs(p.V) * 0.9, 0, 1);
            var ink = fast > 0.75 ? Ink.Peak : fast > 0.4 ? Ink.High : p.Home < 0.35 ? Ink.Mid : Ink.Low;
            double x = f.Width / 2 + Math.Cos(p.Angle) * p.R * rx, y = f.Height / 2 + Math.Sin(p.Angle) * p.R * ry;
            // A short tail back along the way it came.
            var back = p.Angle - turn * 0.05;
            var before = Math.Clamp(p.R - p.V * 0.05, 0, 1);
            c.Line(f.Width / 2 + Math.Cos(back) * before * rx, f.Height / 2 + Math.Sin(back) * before * ry, x, y, 1.4, ink, 0.35 + 0.65 * fast);
            c.Rect(x - 0.8, y - 0.8, 1.6, 1.6, ink, 0.75 + 0.25 * fast);
        }
    }
}

/// <summary>Rain on water: a drizzle in the quiet, a downpour when it's loud, and a heavy drop on the beat.</summary>
public sealed class RainVisual : SceneVisual
{
    private readonly BeatDetector _beats = new();
    private readonly List<(double X, double Y, double Land, double Weight)> _drops = [];
    private readonly List<(double X, double Y, double Age, double Weight)> _ripples = [];
    private double _due;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        var shore = f.Height * 0.5;
        _due += dt * (6 + f.Energy * f.Energy * 340) * Math.Clamp(f.Width / 400, 0.3, 3);
        for (; _due >= 1; _due--) Fall(Between(0.3, 0.7));
        if (_beats.Update(f)) Fall(1 + _beats.Strength);

        c.Line(0, shore, f.Width, shore, 1, Ink.Muted, 0.5);
        for (var i = _ripples.Count - 1; i >= 0; i--)
        {
            var r = _ripples[i];
            r.Age += dt / (0.7 + r.Weight * 0.5);
            if (r.Age >= 1 || r.Y > f.Height || r.X > f.Width) { _ripples.RemoveAt(i); continue; }
            _ripples[i] = r;
            var near = 0.4 + 0.6 * (r.Y - shore) / (f.Height - shore);
            var size = (3 + 26 * r.Weight * r.Age) * near;
            var ink = r.Weight > 1 ? Ink.Mid : Ink.Low;
            c.Ellipse(r.X, r.Y, size, size * 0.28, 1.2, ink, Math.Sqrt(1 - r.Age));
            if (r.Weight > 1) c.Ellipse(r.X, r.Y, size * 0.6, size * 0.17, 1, ink, (1 - r.Age) * 0.7);
            // The splash, thrown up for a moment.
            if (r.Age < 0.25) c.Line(r.X, r.Y, r.X, Math.Max(0, r.Y - 7 * r.Weight * near * Math.Sin(r.Age * 4 * Math.PI)), 1, Ink.Peak, 0.9);
        }
        var speed = f.Height * 1.9 + 60;
        for (var i = _drops.Count - 1; i >= 0; i--)
        {
            var d = _drops[i];
            d.Y += speed * dt;
            if (d.Y >= d.Land || d.X > f.Width)
            {
                _drops.RemoveAt(i);
                if (_ripples.Count < 220) _ripples.Add((d.X, Math.Clamp(d.Land, shore, f.Height), 0, d.Weight));
                continue;
            }
            _drops[i] = d;
            var length = f.Height * 0.05 + 5 * d.Weight;
            c.Line(d.X, Math.Max(0, d.Y - length), d.X, d.Y, d.Weight > 1 ? 1.8 : 1, d.Weight > 1 ? Ink.Peak : Ink.Low, 0.35 + 0.4 * Math.Min(1, d.Weight));
        }

        void Fall(double weight)
        {
            // More land far off than near, as they would.
            if (_drops.Count < 220) _drops.Add((Between(0, f.Width), 0, shore + (f.Height - shore) * (0.05 + 0.93 * Random.NextDouble()), weight));
        }
    }
}

/// <summary>Rows of pixel aliens marching to the beat, hopping with their band, and a ship that fires on it.</summary>
public sealed class InvadersVisual : SceneVisual
{
    // Our own three, each in two poses; # is a lit pixel.
    private static readonly string[][] Sprites =
    [
        ["..#...#..", "...###...", "..#####..", ".##.#.##.", ".#######.", "..#.#.#..", ".#.....#."],
        ["..#...#..", "...###...", "..#####..", ".##.#.##.", ".#######.", ".#.#.#.#.", "...#.#..."],
        [".#.....#.", "#.#####.#", "###.#.###", "#########", ".#######.", "..#...#..", ".#.....#."],
        [".#.....#.", "..#####..", ".##.#.##.", "#########", "#########", "#.#...#.#", "..#...#.."],
        ["...###...", ".#######.", "#########", "##..#..##", "#########", "..##.##..", "##.....##"],
        ["...###...", ".#######.", "#########", "##..#..##", "#########", ".##...##.", "..##.##.."],
    ];
    private const int SpriteW = 9, SpriteH = 7, PitchX = 13, PitchY = 10;
    private static readonly Ink[] RowInks = [Ink.High, Ink.Mid, Ink.Low];

    private readonly BeatDetector _beats = new();
    private readonly List<(double X, double Y)> _shots = [];
    private readonly List<(double X, double Y, double Age)> _bursts = [];
    private bool[,] _alive = new bool[0, 0];
    private int _pose, _direction = 1;
    private double _march, _idle, _ship = 0.5;

    protected override void Draw(ICanvas c, VisualFrame f, double dt)
    {
        var p = Math.Max(1, f.Height / 95); // the size of a sprite's pixel
        var cols = Math.Clamp((int)((f.Width * 0.86) / (PitchX * p)), 1, 40);
        var rows = Math.Clamp((int)((f.Height - 24 * p) / (PitchY * p)), 1, 5);
        if (_alive.GetLength(0) != rows || _alive.GetLength(1) != cols) Muster(rows, cols);

        var beat = _beats.Update(f);
        _idle += dt;
        var room = Math.Max(0, f.Width - cols * PitchX * p);
        if (beat || _idle > 0.9)
        {
            _idle = 0;
            _pose ^= 1;
            _march += _direction * 3 * p;
            if (_march >= room || _march <= 0) _direction = _march <= 0 ? 1 : -1;
        }
        _march = Math.Clamp(_march, 0, room);

        var alive = 0;
        for (var row = 0; row < rows; row++)
        for (var col = 0; col < cols; col++)
        {
            if (!_alive[row, col]) continue;
            alive++;
            var level = f.LevelAt(cols == 1 ? 0 : (double)col / (cols - 1));
            var (x, y) = Place(row, col);
            Sprite(Sprites[row % 3 * 2 + _pose], x, y - level * 2.5 * p, RowInks[row % 3], 0.45 + 0.55 * level);
        }
        if (alive == 0) Muster(rows, cols);

        // The ship slides under the loudest band and fires on the beat.
        var loudest = 0;
        for (var i = 1; i < f.Levels.Length; i++) if (f.Levels[i] > f.Levels[loudest]) loudest = i;
        var aim = f.Energy < 0.02 ? 0.5 : (loudest + 0.5) / f.Levels.Length;
        _ship += (aim - _ship) * Math.Min(1, dt * 2.5);
        var shipX = Math.Clamp(_ship * f.Width, 6 * p, Math.Max(6 * p, f.Width - 6 * p));
        var ground = f.Height - 1;
        c.Rect(shipX - 5 * p, ground - 3 * p, 10 * p, 3 * p, Ink.Low);
        c.Rect(shipX - p, ground - 5 * p, 2 * p, 2 * p, Ink.Low);
        if (beat && _shots.Count < 12) _shots.Add((shipX, ground - 6 * p));

        for (var i = _shots.Count - 1; i >= 0; i--)
        {
            var (x, y) = _shots[i];
            y -= f.Height * 1.3 * dt;
            if (y < 0 || x > f.Width || Hit(x, y)) { _shots.RemoveAt(i); continue; }
            _shots[i] = (x, y);
            c.Rect(x - p / 2, y, p, Math.Min(4 * p, f.Height - y), Ink.Peak);
        }
        for (var i = _bursts.Count - 1; i >= 0; i--)
        {
            var b = _bursts[i];
            b.Age += dt * 3;
            if (b.Age >= 1 || b.X > f.Width || b.Y > f.Height) { _bursts.RemoveAt(i); continue; }
            _bursts[i] = b;
            for (var k = 0; k < 8; k++)
            {
                var angle = Math.PI * k / 4 + 0.4;
                var r = (2 + 6 * b.Age) * p;
                double x = Math.Clamp(b.X + Math.Cos(angle) * r, 0, f.Width), y = Math.Clamp(b.Y + Math.Sin(angle) * r, 0, f.Height);
                c.Rect(x - p / 2, y - p / 2, p, p, Ink.Peak, 1 - b.Age);
            }
        }

        (double X, double Y) Place(int row, int col) => (_march + (col * PitchX + 2) * p, (row * PitchY + 4) * p);

        bool Hit(double x, double y)
        {
            for (var row = rows - 1; row >= 0; row--)
            for (var col = 0; col < cols; col++)
            {
                var (ax, ay) = Place(row, col);
                if (!_alive[row, col] || x < ax - p || x > ax + (SpriteW + 1) * p || y < ay || y > ay + SpriteH * p) continue;
                _alive[row, col] = false;
                _bursts.Add((ax + SpriteW * p / 2, ay + SpriteH * p / 2, 0));
                return true;
            }
            return false;
        }

        void Sprite(string[] lines, double x, double y, Ink ink, double alpha)
        {
            for (var r = 0; r < SpriteH; r++)
            {
                var line = lines[r];
                for (var from = 0; from < SpriteW; from++)
                {
                    if (line[from] != '#') continue;
                    var to = from;
                    while (to < SpriteW && line[to] == '#') to++;
                    c.Rect(x + from * p, y + r * p, (to - from) * p, p, ink, alpha);
                    from = to;
                }
            }
        }
    }

    private void Muster(int rows, int cols)
    {
        _alive = new bool[rows, cols];
        for (var r = 0; r < rows; r++) for (var col = 0; col < cols; col++) _alive[r, col] = true;
    }
}
