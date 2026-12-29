using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Visuals;

namespace OmarchyAmp.Avalonia.Controls;

/// <summary>The visualizers, in the order V steps through them.</summary>
public enum VisualizerMode
{
    Bars, Scope, Mirror, Columns, Flame, Matrix, Retro, Pulse, Heartbeat, Fireworks, Nightrider,
    Starfield, Spectrogram, Terrain, Tunnel, Meters, Kaleidoscope, Plasma, Lava, Skyline, Particles, Rain, Invaders, Off,
}

public static class VisualizerModes
{
    /// <summary>What V (and a click, and <c>vis next</c>) steps to.</summary>
    public static VisualizerMode Next(VisualizerMode mode)
    {
        var all = Enum.GetValues<VisualizerMode>();
        return all[(Array.IndexOf(all, mode) + 1) % all.Length];
    }

    /// <summary>A line for the right-click menu and the guide.</summary>
    public static string Describe(VisualizerMode mode) => mode switch
    {
        VisualizerMode.Bars => "Spectrum bars with falling peaks",
        VisualizerMode.Scope => "The waveform, as an oscilloscope",
        VisualizerMode.Mirror => "Bars mirrored about the centre line",
        VisualizerMode.Columns => "Thin columns with hanging peaks",
        VisualizerMode.Flame => "Fire fed by the spectrum",
        VisualizerMode.Matrix => "Falling code, faster when it's loud",
        VisualizerMode.Retro => "Synthwave sun, mountains and grid",
        VisualizerMode.Pulse => "A disc breathing with the bass, rings on the beat",
        VisualizerMode.Heartbeat => "A heart monitor beating with the music",
        VisualizerMode.Fireworks => "A burst on every beat",
        VisualizerMode.Nightrider => "K.I.T.T.'s scanner, sweeping while it waits",
        VisualizerMode.Starfield => "Flying through stars, to warp on the beat",
        VisualizerMode.Spectrogram => "The last few seconds as a heat map",
        VisualizerMode.Terrain => "The spectrum as hills rolling towards you",
        VisualizerMode.Tunnel => "Rings in the shape of the sound, rushing past",
        VisualizerMode.Meters => "Two analogue VU meters, left and right",
        VisualizerMode.Kaleidoscope => "Turning flowers of the spectrum and the waveform",
        VisualizerMode.Plasma => "Slow waves of colour, swelling with the bass",
        VisualizerMode.Lava => "A lava lamp, warmed by the bass",
        VisualizerMode.Skyline => "A city's windows, lit by the spectrum",
        VisualizerMode.Particles => "A swirling cloud, blown outwards by the bass",
        VisualizerMode.Rain => "Rain on water, heavier when it's loud",
        VisualizerMode.Invaders => "Pixel aliens marching to the beat",
        _ => "No visualizer",
    };
}

/// <summary>
/// Draws the spectrum as segmented bars with peak caps (green → yellow → red, from the theme),
/// the waveform as an oscilloscope, or <see cref="Nightrider"/>'s K.I.T.T. display. The owner feeds
/// it with <see cref="SetFrame"/> and it redraws.
/// </summary>
public sealed class SpectrumView : Control
{
    public static readonly StyledProperty<VisualizerMode> ModeProperty =
        AvaloniaProperty.Register<SpectrumView, VisualizerMode>(nameof(Mode));

    private float[] _levels = [];
    private float[] _peaks = [];
    private float[] _wave = [];
    private (double Left, double Right) _loudness;
    private Color _low = Colors.LimeGreen, _mid = Colors.Yellow, _high = Colors.Red;
    private IBrush[] _segmentBrushes = [];
    private IBrush _peakBrush = Brushes.White;
    private IPen _scopePen = new Pen(Brushes.LimeGreen, 1.5);
    private IBrush _gridBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
    // The others draw through a canvas in the theme's colours: Ink.Peak, Low, Mid, High, Muted.
    private Color[] _inks = [Colors.White, Colors.LimeGreen, Colors.Yellow, Colors.Red, Colors.Gray];
    private readonly Dictionary<VisualizerMode, Visualizer> _visuals = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastVisual;
    private VisualizerMode _lastMode;

    static SpectrumView()
    {
        AffectsRender<SpectrumView>(ModeProperty);
        ClipToBoundsProperty.OverrideDefaultValue<SpectrumView>(true); // rings and sparks may reach past the strip
    }

    public VisualizerMode Mode
    {
        get => GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public void SetPalette(ThemePalette p)
    {
        _low = Color.Parse(p.BarLow);
        _mid = Color.Parse(p.BarMid);
        _high = Color.Parse(p.BarHigh);
        _segmentBrushes = [];
        _peakBrush = new SolidColorBrush(Color.Parse(p.Peak));
        _scopePen = new Pen(new SolidColorBrush(Color.Parse(p.BarLow)), 1.5);
        var grid = Color.Parse(p.Muted);
        _inks = [Color.Parse(p.Peak), _low, _mid, _high, grid];
        _canvas.Clear();
        _gridBrush = new SolidColorBrush(Color.FromArgb(90, grid.R, grid.G, grid.B));
        InvalidateVisual();
    }

    public void SetFrame(float[] levels, float[] peaks, float[] wave, (double Left, double Right) loudness)
    {
        _loudness = loudness;
        _levels = levels;
        _peaks = peaks;
        _wave = wave;
        InvalidateVisual();
    }

    /// <summary>
    /// The drawings are in pixels, made for the player's 64-pixel strip. A large window magnifies them,
    /// so segments, cells and sparks grow with it and a full screen costs no more to draw than a small window.
    /// </summary>
    public static double ScaleFor(double width, double height) =>
        Math.Max(1, Math.Min(height / 64, Math.Sqrt(width * height / 96000)));

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        var scale = ScaleFor(w, h);
        using var scaled = context.PushTransform(Matrix.CreateScale(scale, scale));
        w /= scale;
        h /= scale;
        switch (Mode)
        {
            case VisualizerMode.Bars: RenderBars(context, w, h); break;
            case VisualizerMode.Scope: RenderScope(context, w, h); break;
            case VisualizerMode.Off: break;
            default: RenderVisual(context, w, h); break;
        }
    }

    private readonly InkCanvas _canvas = new();

    private void RenderVisual(DrawingContext context, double w, double h)
    {
        var now = _clock.Elapsed;
        // A visual that was just switched to starts from now, not from when it was last shown.
        var elapsed = Mode == _lastMode ? (now - _lastVisual).TotalSeconds : 1 / 60.0;
        _lastVisual = now;
        _lastMode = Mode;
        if (!_visuals.TryGetValue(Mode, out var visual))
        {
            if (Visualizer.Create(Mode.ToString()) is not { } made) return;
            _visuals[Mode] = visual = made;
        }
        _canvas.Begin(context, _inks);
        visual.Draw(_canvas, new VisualFrame(_levels, _peaks, _wave, elapsed, w, h) { Left = _loudness.Left, Right = _loudness.Right });
    }

    /// <summary>The visuals' canvas on an Avalonia drawing context, with brushes and pens kept by colour and alpha.</summary>
    private sealed class InkCanvas : ICanvas
    {
        private DrawingContext? _context;
        private Color[] _inks = [];
        private readonly Dictionary<(Ink, int), IBrush> _brushes = [];
        private readonly Dictionary<(Ink, int, double), IPen> _pens = [];

        public void Begin(DrawingContext context, Color[] inks)
        {
            _context = context;
            if (!ReferenceEquals(inks, _inks)) Clear();
            _inks = inks;
        }

        public void Clear()
        {
            _brushes.Clear();
            _pens.Clear();
        }

        private IBrush Brush(Ink ink, double alpha)
        {
            var key = (ink, (int)Math.Round(Math.Clamp(alpha, 0, 1) * 32));
            if (!_brushes.TryGetValue(key, out var brush))
            {
                var c = _inks[(int)ink];
                _brushes[key] = brush = new SolidColorBrush(Color.FromArgb((byte)(c.A * key.Item2 / 32), c.R, c.G, c.B));
            }
            return brush;
        }

        private IPen Pen(Ink ink, double alpha, double thickness)
        {
            var key = (ink, (int)Math.Round(Math.Clamp(alpha, 0, 1) * 32), thickness);
            if (!_pens.TryGetValue(key, out var pen)) _pens[key] = pen = new Pen(Brush(ink, alpha), thickness);
            return pen;
        }

        public void Rect(double x, double y, double width, double height, Ink ink, double alpha = 1)
        {
            if (width > 0 && height > 0 && alpha > 0.01) _context!.FillRectangle(Brush(ink, alpha), new Rect(x, y, width, height));
        }

        public void Line(double x1, double y1, double x2, double y2, double thickness, Ink ink, double alpha = 1)
        {
            if (alpha > 0.01) _context!.DrawLine(Pen(ink, alpha, thickness), new Point(x1, y1), new Point(x2, y2));
        }

        public void Polyline(ReadOnlySpan<double> xy, double thickness, Ink ink, double alpha = 1)
        {
            if (xy.Length < 4 || alpha <= 0.01) return;
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(xy[0], xy[1]), false);
                for (var i = 2; i + 1 < xy.Length; i += 2) g.LineTo(new Point(xy[i], xy[i + 1]));
                g.EndFigure(false);
            }
            _context!.DrawGeometry(null, Pen(ink, alpha, thickness), geometry);
        }

        public void Ellipse(double cx, double cy, double rx, double ry, double thickness, Ink ink, double alpha = 1)
        {
            if (alpha <= 0.01 || rx <= 0 || ry <= 0) return;
            var center = new Point(cx, cy);
            if (thickness <= 0) _context!.DrawEllipse(Brush(ink, alpha), null, center, rx, ry);
            else _context!.DrawEllipse(null, Pen(ink, alpha, thickness), center, rx, ry);
        }
    }

    private void RenderBars(DrawingContext context, double w, double h)
    {
        var n = _levels.Length;
        if (n == 0) return;
        const double gap = 2;
        const double segment = 3, segmentGap = 1; // Winamp-ish LED segments
        var period = segment + segmentGap;
        var barWidth = Math.Max(1, (w - gap * (n - 1)) / n);
        var segments = Math.Max(1, (int)(h / period));
        var brushes = SegmentBrushes(segments);

        for (var i = 0; i < n; i++)
        {
            var x = i * (barWidth + gap);
            var lit = (int)Math.Round(_levels[i] * segments);
            // Colour marks loudness (segment height), not bar length.
            for (var s = 0; s < lit; s++)
                context.FillRectangle(brushes[s], new Rect(x, h - (s + 1) * period + segmentGap, barWidth, segment));

            if (_peaks[i] > 0.01)
            {
                var y = h - _peaks[i] * h;
                context.FillRectangle(_peakBrush, new Rect(x, Math.Clamp(y - 2, 0, h - 2), barWidth, 2));
            }
        }
    }

    private IBrush[] SegmentBrushes(int count)
    {
        if (_segmentBrushes.Length == count) return _segmentBrushes;
        _segmentBrushes = new IBrush[count];
        for (var s = 0; s < count; s++)
        {
            var t = count == 1 ? 0 : (double)s / (count - 1);
            var c = t < 0.45 ? _low : t < 0.75 ? Lerp(_low, _mid, (t - 0.45) / 0.3) : Lerp(_mid, _high, (t - 0.75) / 0.25);
            _segmentBrushes[s] = new SolidColorBrush(c);
        }
        return _segmentBrushes;
    }

    private static Color Lerp(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private void RenderScope(DrawingContext context, double w, double h)
    {
        var mid = h / 2;
        context.FillRectangle(_gridBrush, new Rect(0, mid, w, 1));
        if (_wave.Length < 2) return;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < _wave.Length; i++)
            {
                var x = i * w / (_wave.Length - 1);
                var y = mid - Math.Clamp(_wave[i] * 1.6, -1, 1) * (mid - 1);
                if (i == 0) g.BeginFigure(new Point(x, y), false); else g.LineTo(new Point(x, y));
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, _scopePen, geometry);
    }
}
