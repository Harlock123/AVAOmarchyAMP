namespace OmarchyAmp.Core.Visuals;

/// <summary>The theme's visualizer colours: the peak cap's (near white), then the bars' green, amber and red, and the muted text colour.</summary>
public enum Ink { Peak, Low, Mid, High, Muted }

/// <summary>What a visualizer draws on, in pixels from the top left. Alpha is 0 to 1.</summary>
public interface ICanvas
{
    void Rect(double x, double y, double width, double height, Ink ink, double alpha = 1);
    void Line(double x1, double y1, double x2, double y2, double thickness, Ink ink, double alpha = 1);
    void Polyline(ReadOnlySpan<double> xy, double thickness, Ink ink, double alpha = 1);
    /// <summary>A ring of the given thickness, or a filled ellipse when the thickness is 0.</summary>
    void Ellipse(double cx, double cy, double rx, double ry, double thickness, Ink ink, double alpha = 1);
}

/// <summary>
/// One frame: the spectrum (bands from bass to treble, 0 to 1) and its peaks, the newest stretch of
/// the waveform (-1 to 1), the seconds since the last frame, and the size to fill.
/// </summary>
public readonly record struct VisualFrame(float[] Levels, float[] Peaks, float[] Wave, double Elapsed, double Width, double Height)
{
    /// <summary>The spectrum at a fraction of the way from bass (0) to treble (1), between bands.</summary>
    public double LevelAt(double t) => Sample(Levels, t);

    /// <summary><see cref="LevelAt"/> for any row of bands (an earlier frame's, say).</summary>
    public static double Sample(float[] levels, double t)
    {
        if (levels.Length == 0) return 0;
        var at = Math.Clamp(t, 0, 1) * (levels.Length - 1);
        var i = (int)at;
        var next = Math.Min(i + 1, levels.Length - 1);
        return Math.Clamp(levels[i] + (levels[next] - levels[i]) * (at - i), 0, 1);
    }

    /// <summary>How loud each speaker is now: RMS, where 1 is full scale.</summary>
    public double Left { get; init; }
    public double Right { get; init; }

    /// <summary>The bass: the mean of the lowest eighth of the bands.</summary>
    public double Bass => Mean(0, Math.Max(1, Levels.Length / 8));

    public double Energy => Mean(0, Levels.Length);

    private double Mean(int from, int count)
    {
        if (Levels.Length == 0 || count <= 0) return 0;
        double sum = 0;
        for (var i = from; i < from + count && i < Levels.Length; i++) sum += Levels[i];
        return Math.Clamp(sum / count, 0, 1);
    }
}

/// <summary>A visualizer: it keeps its own motion between frames.</summary>
public abstract class Visualizer
{
    public abstract void Draw(ICanvas canvas, VisualFrame frame);

    /// <summary>The bars' colour scale: green, then amber, then red as <paramref name="t"/> goes from 0 to 1.</summary>
    protected static Ink Heat(double t) => t < 0.45 ? Ink.Low : t < 0.75 ? Ink.Mid : Ink.High;

    /// <summary>Every visualizer's random numbers start the same, so tests (and pictures) repeat.</summary>
    protected readonly Random Random = new(1986);

    /// <summary>The frame's time step, never so large that motion leaps after a pause.</summary>
    protected static double Step(VisualFrame f) => Math.Clamp(f.Elapsed, 0, 0.1);

    public static Visualizer? Create(string name) => name.ToLowerInvariant() switch
    {
        "mirror" => new MirrorVisual(),
        "columns" => new ColumnsVisual(),
        "flame" => new FlameVisual(),
        "matrix" => new MatrixVisual(),
        "retro" => new RetroVisual(),
        "pulse" => new PulseVisual(),
        "heartbeat" => new HeartbeatVisual(),
        "fireworks" => new FireworksVisual(),
        "nightrider" => new NightriderVisual(),
        "starfield" => new StarfieldVisual(),
        "spectrogram" => new SpectrogramVisual(),
        "terrain" => new TerrainVisual(),
        "tunnel" => new TunnelVisual(),
        "meters" => new MetersVisual(),
        "kaleidoscope" => new KaleidoscopeVisual(),
        "plasma" => new PlasmaVisual(),
        "lava" => new LavaVisual(),
        "skyline" => new SkylineVisual(),
        "particles" => new ParticlesVisual(),
        "rain" => new RainVisual(),
        "invaders" => new InvadersVisual(),
        _ => null,
    };
}

/// <summary>
/// Finds the beat: the bass jumping well above its recent average or, over a steady bass line (levels
/// are in decibels, so a kick on top of one adds little), into the top of its own recent range.
/// </summary>
public sealed class BeatDetector
{
    private double _average = -1;
    private double _since = 10;
    private double _low, _high; // the recent range
    private bool _armed = true; // the bass has dropped back since the last jump

    /// <summary>How hard the last beat hit (0 to 1).</summary>
    public double Strength { get; private set; }

    public bool Update(VisualFrame frame)
    {
        var dt = Math.Clamp(frame.Elapsed, 0, 0.1);
        var bass = frame.Bass;
        _since += dt;
        if (_average < 0)
        {
            _average = _low = _high = bass; // the first frame sets the level, so the start of a song isn't all beats
            return false;
        }
        _low = Math.Min(bass, _low + (_average - _low) * dt * 0.4);
        _high = Math.Max(bass, _high + (_average - _high) * dt * 0.4);
        var range = _high - _low;
        if (bass < _low + range * 0.5) _armed = true;
        var jump = _armed && range > 0.25 && bass > _low + range * 0.75;
        var beat = bass > 0.12 && (jump || bass > _average * 1.3 + 0.03) && _since > 0.22;
        // The average follows the bass over about half a second.
        _average += (bass - _average) * Math.Min(1, dt * 2);
        if (!beat) return false;
        _since = 0;
        _armed = false;
        Strength = Math.Clamp(bass, 0.2, 1);
        return true;
    }
}

/// <summary>The spectrum mirrored about the centre line, in LED segments, with peaks above and below.</summary>
public sealed class MirrorVisual : Visualizer
{
    public override void Draw(ICanvas c, VisualFrame f)
    {
        var n = f.Levels.Length;
        if (n == 0) return;
        const double gap = 2, segment = 2, period = 3;
        var barWidth = Math.Max(1, (f.Width - gap * (n - 1)) / n);
        var mid = f.Height / 2;
        var segments = Math.Max(1, (int)(mid / period));
        for (var i = 0; i < n; i++)
        {
            var x = i * (barWidth + gap);
            var lit = (int)Math.Round(Math.Clamp(f.Levels[i], 0, 1) * segments);
            for (var s = 0; s < lit; s++)
            {
                var ink = Heat((double)s / segments);
                c.Rect(x, mid - (s + 1) * period + 1, barWidth, segment, ink);
                c.Rect(x, mid + s * period, barWidth, segment, ink);
            }
            if (i < f.Peaks.Length && f.Peaks[i] > 0.02)
            {
                var reach = Math.Clamp(f.Peaks[i], 0, 1) * mid;
                c.Rect(x, Math.Max(0, mid - reach - 1), barWidth, 1, Ink.Peak);
                c.Rect(x, Math.Min(f.Height - 1, mid + reach), barWidth, 1, Ink.Peak);
            }
        }
    }
}

/// <summary>Many thin columns, smoothly between the bands, each with a peak that holds and then falls.</summary>
public sealed class ColumnsVisual : Visualizer
{
    private double[] _peaks = [];
    private double[] _held = [];

    public override void Draw(ICanvas c, VisualFrame f)
    {
        const double pitch = 3, width = 2;
        var count = Math.Max(1, (int)(f.Width / pitch));
        if (_peaks.Length != count)
        {
            _peaks = new double[count];
            _held = new double[count];
        }
        var dt = Step(f);
        for (var i = 0; i < count; i++)
        {
            var level = f.LevelAt(count == 1 ? 0 : (double)i / (count - 1));
            var x = i * pitch;
            var top = f.Height * (1 - level);
            if (level > 0.01)
            {
                // The upper part of a tall column turns amber, then red.
                c.Rect(x, top, width, f.Height - top, Ink.Low);
                if (level > 0.45) c.Rect(x, top, width, f.Height * (level - 0.45), Ink.Mid);
                if (level > 0.75) c.Rect(x, top, width, f.Height * (level - 0.75), Ink.High);
            }
            if (level >= _peaks[i])
            {
                _peaks[i] = level;
                _held[i] = 0.35;
            }
            else if ((_held[i] -= dt) <= 0) _peaks[i] = Math.Max(0, _peaks[i] - dt * 0.7);
            if (_peaks[i] > 0.02) c.Rect(x, Math.Max(0, Math.Min(f.Height - 1, f.Height * (1 - _peaks[i]) - 2)), width, 1, Ink.Peak);
        }
    }
}

/// <summary>The demoscene fire: each column's band feeds the bottom row, and the heat rises, spreads and cools.</summary>
public sealed class FlameVisual : Visualizer
{
    private const double Cell = 4;
    private double[,] _heat = new double[0, 0];
    private double _carry;

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var cols = Math.Max(1, (int)(f.Width / Cell));
        var rows = Math.Max(2, (int)(f.Height / Cell));
        if (_heat.GetLength(0) != rows || _heat.GetLength(1) != cols) _heat = new double[rows, cols];

        // The fire moves at 60 steps a second whatever the frame rate.
        _carry += Step(f);
        while (_carry >= 1 / 60.0)
        {
            _carry -= 1 / 60.0;
            for (var x = 0; x < cols; x++)
            {
                var level = f.LevelAt((double)x / Math.Max(1, cols - 1));
                _heat[rows - 1, x] = Math.Clamp(level * 1.1 + (Random.NextDouble() - 0.5) * 0.4 * level, 0, 1);
            }
            for (var y = 0; y < rows - 1; y++)
            for (var x = 0; x < cols; x++)
            {
                var drift = x + Random.Next(-1, 2);
                var below = _heat[y + 1, Math.Clamp(drift, 0, cols - 1)];
                var left = _heat[y + 1, Math.Max(0, x - 1)];
                var right = _heat[y + 1, Math.Min(cols - 1, x + 1)];
                var cooled = (below * 2 + left + right) / 4 - 0.72 / rows * (0.5 + Random.NextDouble());
                _heat[y, x] = Math.Max(0, cooled);
            }
        }

        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
        {
            var heat = _heat[y, x];
            if (heat < 0.06) continue;
            // Embers are red, the body amber, the hottest tips white.
            var ink = heat > 0.88 ? Ink.Peak : heat > 0.5 ? Ink.Mid : Ink.High;
            c.Rect(x * Cell, f.Height - (rows - y) * Cell, Cell, Cell, ink, Math.Min(1, heat * 1.6));
        }
    }
}

/// <summary>Falling code: streams in each column, faster and more often where that band is loud.</summary>
public sealed class MatrixVisual : Visualizer
{
    private const double Pitch = 6, Glyph = 4;
    private readonly List<(int Column, double Head, double Speed, int Length, int Seed)> _drops = [];

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var cols = Math.Max(1, (int)(f.Width / Pitch));
        var dt = Step(f);
        for (var x = 0; x < cols; x++)
        {
            var level = f.LevelAt((double)x / Math.Max(1, cols - 1));
            if (Random.NextDouble() < dt * (0.02 + level * 6) && _drops.Count < 400)
                _drops.Add((x, 0, 25 + level * 90 + Random.NextDouble() * 15, 3 + (int)(level * 8) + Random.Next(3), Random.Next()));
        }
        for (var i = _drops.Count - 1; i >= 0; i--)
        {
            var d = _drops[i];
            d.Head += d.Speed * dt;
            if (d.Column >= cols || d.Head - d.Length * (Glyph + 1) > f.Height) { _drops.RemoveAt(i); continue; }
            _drops[i] = d;
            for (var k = 0; k < d.Length; k++)
            {
                var y = d.Head - k * (Glyph + 1);
                if (y < 0 || y + Glyph > f.Height) continue;
                // A glyph is a little block whose shape flickers with its place in the stream.
                var shape = (d.Seed + k * 7 + (int)(d.Head / (Glyph + 1))) % 4;
                var w = shape switch { 0 => Glyph, 1 => Glyph - 1, 2 => Glyph - 2, _ => Glyph - 1 };
                var ink = k == 0 ? Ink.Peak : Ink.Low;
                c.Rect(d.Column * Pitch + (Glyph - w) / 2, y, w, Glyph - (shape == 2 ? 1 : 0), ink, k == 0 ? 1 : 1 - (double)k / d.Length * 0.85);
            }
        }
    }
}

/// <summary>Synthwave: a striped sun swelling with the bass, the spectrum as mountains, and a grid rolling towards you.</summary>
public sealed class RetroVisual : Visualizer
{
    private double _roll;
    private double _sun;

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var w = f.Width;
        var h = f.Height;
        var horizon = Math.Round(h * 0.5);
        var depth = h - horizon;
        var dt = Step(f);
        _sun += (f.Bass - _sun) * Math.Min(1, dt * 8);

        // The sun: a half disc on the horizon, its stripes widening towards the bottom.
        var radius = horizon * (0.7 + 0.3 * _sun);
        for (var dy = radius; dy > 0; dy -= 3)
        {
            var thickness = 2 - Math.Min(1.5, (radius - dy) / radius * 1.5 * (dy < radius * 0.5 ? 1.4 : 0.6));
            var half = Math.Sqrt(radius * radius - dy * dy);
            c.Rect(w / 2 - half, horizon - dy, half * 2, Math.Max(0.5, thickness), dy > radius * 0.5 ? Ink.Mid : Ink.High);
        }

        // Mountains: the spectrum, mirrored from the centre outwards, bass in the middle.
        const int points = 64;
        Span<double> ridge = stackalloc double[(points + 1) * 2];
        for (var i = 0; i <= points; i++)
        {
            var t = Math.Abs(i - points / 2.0) / (points / 2.0);
            ridge[i * 2] = w * i / points;
            ridge[i * 2 + 1] = horizon - f.LevelAt(t) * horizon * 0.85;
        }
        c.Polyline(ridge, 1.5, Ink.High);
        c.Line(0, horizon, w, horizon, 1, Ink.Peak, 0.8);

        // The floor: lines to the vanishing point, and rows rolling closer, faster with the music.
        _roll = (_roll + dt * (0.4 + f.Energy * 2.5)) % 1;
        for (var i = -12; i <= 12; i++)
        {
            // From the horizon to the bottom edge, or to the side where it leaves the strip.
            double x0 = w / 2 + i * w / 60, x1 = w / 2 + i * w / 8, y1 = h;
            if (x1 < 0 || x1 > w)
            {
                var edge = x1 < 0 ? 0 : w;
                if ((x0 - edge) * (x1 - edge) > 0) continue;
                y1 = horizon + (edge - x0) / (x1 - x0) * depth;
                x1 = edge;
            }
            c.Line(x0, horizon, x1, y1, 1, Ink.Low, 0.55);
        }
        for (var i = 0; i < 6; i++)
        {
            var t = (i + _roll) / 6;
            var y = horizon + depth * t * t;
            c.Line(0, y, w, y, 1, Ink.Low, 0.25 + 0.6 * t);
        }
    }
}

/// <summary>A disc breathing with the bass, and a ring sent out on every beat.</summary>
public sealed class PulseVisual : Visualizer
{
    private readonly BeatDetector _beats = new();
    private readonly List<(double Radius, double Life, double Strength)> _rings = [];
    private double _size;

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var dt = Step(f);
        var cx = f.Width / 2;
        var cy = f.Height / 2;
        var room = f.Height / 2 - 2;
        _size += (f.Bass - _size) * Math.Min(1, dt * 12);
        var radius = room * (0.25 + 0.75 * _size);
        if (_beats.Update(f) && _rings.Count < 24) _rings.Add((radius, 1, _beats.Strength));

        for (var i = _rings.Count - 1; i >= 0; i--)
        {
            var (r, life, strength) = _rings[i];
            life -= dt / 1.4;
            r += dt * (40 + 90 * strength);
            if (life <= 0 || r > f.Width / 2) { _rings.RemoveAt(i); continue; }
            _rings[i] = (r, life, strength);
            c.Ellipse(cx, cy, r, r, 1.5, Ink.Low, life * 0.9);
        }
        // The spectrum as spokes round the disc, mirrored left and right.
        var spokes = Math.Max(8, f.Levels.Length);
        for (var i = 0; i < spokes; i++)
        {
            var angle = Math.PI * 2 * i / spokes;
            var level = f.LevelAt(1 - Math.Abs(Math.Cos(angle))); // bass flares to both sides, treble up and down
            // The strip is wide and short: spokes reach far sideways but stop at the top and bottom.
            var inner = radius + 2;
            var across = inner + level * room * 3;
            var up = inner + level * Math.Max(0, room - inner);
            c.Line(cx + Math.Cos(angle) * inner, cy + Math.Sin(angle) * Math.Min(inner, room), cx + Math.Cos(angle) * across, cy + Math.Sin(angle) * Math.Min(up, room), 1.5, Heat(level));
        }
        c.Ellipse(cx, cy, radius, radius, 0, Ink.High, 0.35 + 0.4 * _size);
        c.Ellipse(cx, cy, radius, radius, 2, Ink.Mid);
    }
}

/// <summary>A heart monitor: the trace sweeps across, flat in silence, with a beat of the heart for every beat of the music.</summary>
public sealed class HeartbeatVisual : Visualizer
{
    private const double Speed = 110; // pixels a second
    private readonly BeatDetector _beats = new();
    private double[] _trace = [];
    private double _cursor;
    private double _beatTime = 10;
    private double _strength;

    /// <summary>The PQRST shape, from -1 (down) to 1 (up), over a beat's first 0.36 seconds.</summary>
    public static double Ecg(double t) => t switch
    {
        < 0.08 => 0.15 * Math.Sin(t / 0.08 * Math.PI),           // P
        < 0.12 => 0,
        < 0.14 => -0.15 * (t - 0.12) / 0.02,                     // Q
        < 0.17 => -0.15 + 1.15 * (t - 0.14) / 0.03,              // up to R
        < 0.20 => 1 - 1.35 * (t - 0.17) / 0.03,                  // down past S
        < 0.23 => -0.35 + 0.35 * (t - 0.20) / 0.03,
        < 0.26 => 0,
        < 0.36 => 0.25 * Math.Sin((t - 0.26) / 0.10 * Math.PI),  // T
        _ => 0,
    };

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var count = Math.Max(2, (int)(f.Width / 2));
        if (_trace.Length != count)
        {
            _trace = new double[count];
            _cursor = 0;
        }
        var dt = Step(f);
        if (_beats.Update(f))
        {
            _beatTime = 0;
            _strength = _beats.Strength;
        }

        // Write the samples the cursor passed over this frame.
        var steps = dt * Speed / 2;
        for (var s = 0.0; s < steps; s++)
        {
            _beatTime += 2 / Speed;
            var i = (int)_cursor % count;
            _trace[i] = Ecg(_beatTime) * (0.4 + 0.6 * _strength) + (Random.NextDouble() - 0.5) * 0.03;
            _cursor = (_cursor + 1) % count;
        }

        var mid = f.Height * 0.55;
        var amplitude = f.Height * 0.45;
        for (var gx = 0.0; gx < f.Width; gx += 16) c.Line(gx, 0, gx, f.Height, 1, Ink.Muted, 0.18);
        for (var gy = mid % 16; gy < f.Height; gy += 16) c.Line(0, gy, f.Width, gy, 1, Ink.Muted, 0.18);

        // The trace runs from just after the cursor (oldest) round to the cursor, with a gap ahead of it.
        var head = (int)_cursor;
        const int gap = 6;
        Span<double> points = stackalloc double[count * 2];
        var n = 0;
        for (var k = gap; k < count; k++)
        {
            var i = (head + k) % count;
            if (i == 0 && n > 0)
            {
                c.Polyline(points[..(n * 2)], 1.5, Ink.Low);
                n = 0;
            }
            points[n * 2] = i * 2;
            points[n * 2 + 1] = mid - _trace[i] * amplitude;
            n++;
        }
        if (n > 1) c.Polyline(points[..(n * 2)], 1.5, Ink.Low);
        var last = (head - 1 + count) % count;
        c.Ellipse(last * 2, mid - _trace[last] * amplitude, 2.5, 2.5, 0, Ink.Peak);
    }
}

/// <summary>A burst on every beat, its sparks falling and fading; a quiet sky between songs.</summary>
public sealed class FireworksVisual : Visualizer
{
    private readonly BeatDetector _beats = new();
    private readonly List<(double X, double Y, double Vx, double Vy, double Life, Ink Ink)> _sparks = [];
    private static readonly Ink[] Inks = [Ink.Low, Ink.Mid, Ink.High, Ink.Peak];

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var dt = Step(f);
        if (_beats.Update(f) && _sparks.Count < 800)
        {
            var x = f.Width * (0.08 + Random.NextDouble() * 0.84);
            var y = f.Height * (0.25 + Random.NextDouble() * 0.3);
            var ink = Inks[Random.Next(Inks.Length)];
            var sparks = 14 + (int)(_beats.Strength * 26);
            var speed = 25 + _beats.Strength * 55;
            for (var i = 0; i < sparks; i++)
            {
                var angle = Math.PI * 2 * i / sparks + Random.NextDouble() * 0.3;
                var v = speed * (0.6 + Random.NextDouble() * 0.4);
                _sparks.Add((x, y, Math.Cos(angle) * v, Math.Sin(angle) * v * 0.7, 1, ink));
            }
        }
        for (var i = _sparks.Count - 1; i >= 0; i--)
        {
            var s = _sparks[i];
            s.Life -= dt / 1.3;
            s.Vy += 45 * dt;
            s.Vx *= 1 - dt * 0.8;
            s.X += s.Vx * dt;
            s.Y += s.Vy * dt;
            if (s.Life <= 0 || s.Y > f.Height - 1 || s.Y < 1 || s.X < 1 || s.X > f.Width - 1) { _sparks.RemoveAt(i); continue; }
            _sparks[i] = s;
            c.Rect(s.X - 1, s.Y - 1, 2, 2, s.Life < 0.3 ? Ink.High : s.Ink, Math.Min(1, s.Life * 1.5));
        }
    }
}

/// <summary><see cref="Nightrider"/> drawn on its grid: a block every third row, dots between, as the original's text.</summary>
public sealed class NightriderVisual : Visualizer
{
    private const double Cell = 4;
    private static readonly Ink[] HeatInks = [Ink.Peak, Ink.Low, Ink.Mid, Ink.High]; // the original's white, green, yellow, red
    private readonly Nightrider _model = new();

    public override void Draw(ICanvas c, VisualFrame f)
    {
        var columns = Math.Max(1, (int)(f.Width / Cell));
        var rows = Math.Max(1, (int)(f.Height / Cell));
        _model.Update(f.Levels, f.Elapsed, columns, rows);
        var cellW = f.Width / columns;
        var cellH = f.Height / rows;
        var middle = Nightrider.Middle(rows);
        var block = Math.Max(1, cellW * 1.5);
        var dot = Math.Max(1, Math.Min(cellW, cellH) * 0.5);
        for (var col = 0; col < columns; col++)
        {
            var height = _model.Heights[col];
            if (height < 0) continue;
            var ink = HeatInks[_model.Heat[col]];
            var cx = (col + 0.5) * cellW;
            for (var k = 0; k <= height; k++)
            {
                for (var side = 0; side < (k == 0 ? 1 : 2); side++)
                {
                    var row = side == 0 ? middle + k : middle - k;
                    if (row < 0 || row >= rows) continue;
                    var cy = (row + 0.5) * cellH;
                    if (k % 3 == 0) c.Rect(cx - block / 2, cy - cellH / 2 + 0.5, block, Math.Max(1, cellH - 1), ink);
                    else c.Rect(cx - dot / 2, cy - dot / 2, dot, dot, ink);
                }
            }
        }
    }
}
