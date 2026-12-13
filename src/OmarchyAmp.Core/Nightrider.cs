namespace OmarchyAmp.Core;

/// <summary>
/// The Nightrider visualizer's motion: a K.I.T.T.-style display after HANCORE-linux's
/// cliamp-plugin-nightrider (MIT). Bars bloom symmetrically from the centre; how far they reach
/// follows the loudest band, and each column's height follows its own band. Colour runs from the
/// hot centre (3) to the edges (0). After a moment of silence it falls into an idle sweep: a glow
/// gliding left and right, paced by real time so the frame rate doesn't change its speed.
/// <para>
/// The display is a grid of <c>columns</c> × <c>rows</c> cells, as in the terminal original; every
/// second column, counted from the centre, is a bar. <see cref="Update"/> fills
/// <see cref="Heights"/> (cells above and below the centre line, or -1 for no bar) and
/// <see cref="Heat"/> (0 = edge colour … 3 = centre colour) for the view to draw.
/// </para>
/// </summary>
public sealed class Nightrider
{
    /// <summary>A frame counts as silent when its loudest band is below this.</summary>
    public const float SilenceThreshold = 0.02f;
    /// <summary>1 = any single loud band opens it; 0 = it needs energy across the spectrum.</summary>
    public const double WidthPeak = 1.0;
    /// <summary>Silence before the idle sweep starts (the original's 20 frames).</summary>
    public const double IdleAfterSeconds = 0.33;
    /// <summary>Seconds for one left-to-right pass of the idle sweep.</summary>
    public const double IdleSweepSeconds = 1.2;
    /// <summary>The glow's reach (a fraction of the width), and the idle bars' base and extra height (fractions of half the height).</summary>
    public const double IdleReach = 0.40, IdleBase = 0.25, IdleBump = 0.55;
    public const int Colors = 4;

    private double _silent;
    private double _phase;

    public int[] Heights { get; private set; } = [];
    public int[] Heat { get; private set; } = [];
    public bool Idle { get; private set; }

    /// <summary>The row the bars grow from (0-based).</summary>
    public static int Middle(int rows) => (rows + 1) / 2 - 1;

    public void Update(ReadOnlySpan<float> bands, double elapsedSeconds, int columns, int rows)
    {
        if (Heights.Length != columns)
        {
            Heights = new int[columns];
            Heat = new int[columns];
        }
        Array.Fill(Heights, -1);
        if (columns <= 0 || rows <= 0) return;

        float peak = 0, sum = 0;
        foreach (var v in bands)
        {
            peak = Math.Max(peak, v);
            sum += v;
        }
        var mean = bands.Length > 0 ? sum / bands.Length : 0;

        // Real time, clamped so a stall or a pause can't make the sweep leap.
        var dt = Math.Clamp(elapsedSeconds, 0, 0.3);
        _silent = peak < SilenceThreshold ? _silent + dt : 0;
        Idle = _silent >= IdleAfterSeconds;

        var half = rows / 2.0;
        var midX = columns / 2; // 0-based, so the same column as the original's floor(cols / 2) counted from 1, less one
        if (Idle)
        {
            _phase = (_phase + dt / IdleSweepSeconds) % 2.0;
            var tri = _phase < 1 ? _phase : 2 - _phase; // 0..1..0
            var sweepX = tri * (columns - 1);
            var reach = Math.Max(1, columns * IdleReach);
            for (var c = 0; c < columns; c++)
            {
                if (Math.Abs(c - midX) % 2 != 0) continue;
                var near = Math.Max(0, 1 - Math.Abs(c - sweepX) / reach);
                Heat[c] = Math.Clamp((int)Math.Floor(near * (Colors - 1) + 0.5), 0, Colors - 1);
                Heights[c] = (int)Math.Floor(half * (IdleBase + IdleBump * near));
            }
            return;
        }

        var energy = Math.Min(1.0, WidthPeak * peak + (1 - WidthPeak) * mean);
        var expansion = (int)Math.Floor(energy * (columns / 2.0));
        for (var c = 0; c < columns; c++)
        {
            var distance = Math.Abs(c - midX);
            if (distance % 2 != 0 || distance > expansion || bands.Length == 0) continue;
            var band = Math.Min(bands.Length - 1, (int)Math.Floor(distance / (columns / 2.0) * bands.Length));
            var level = Math.Clamp(bands[band], 0, 1);
            Heights[c] = (int)Math.Floor(level * half * 0.9);
            // Hot at the centre, cooling towards the edges of what's open.
            var heat = expansion > 0 ? Colors - 1 - (int)Math.Floor((double)distance / expansion * (Colors - 1)) : Colors - 1;
            Heat[c] = Math.Clamp(heat, 0, Colors - 1);
        }
    }
}
