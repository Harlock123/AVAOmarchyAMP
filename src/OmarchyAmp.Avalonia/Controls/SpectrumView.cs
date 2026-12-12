using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Controls;

public enum VisualizerMode { Bars, Scope, Off }

/// <summary>
/// Draws the spectrum as segmented bars with peak caps (green → yellow → red, from the theme), or
/// the waveform as an oscilloscope. The owner feeds it with <see cref="SetFrame"/> and it redraws.
/// </summary>
public sealed class SpectrumView : Control
{
    public static readonly StyledProperty<VisualizerMode> ModeProperty =
        AvaloniaProperty.Register<SpectrumView, VisualizerMode>(nameof(Mode));

    private float[] _levels = [];
    private float[] _peaks = [];
    private float[] _wave = [];
    private Color _low = Colors.LimeGreen, _mid = Colors.Yellow, _high = Colors.Red;
    private IBrush[] _segmentBrushes = [];
    private IBrush _peakBrush = Brushes.White;
    private IPen _scopePen = new Pen(Brushes.LimeGreen, 1.5);
    private IBrush _gridBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));

    static SpectrumView() => AffectsRender<SpectrumView>(ModeProperty);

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
        _gridBrush = new SolidColorBrush(Color.FromArgb(90, grid.R, grid.G, grid.B));
        InvalidateVisual();
    }

    public void SetFrame(float[] levels, float[] peaks, float[] wave)
    {
        _levels = levels;
        _peaks = peaks;
        _wave = wave;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        switch (Mode)
        {
            case VisualizerMode.Bars: RenderBars(context, w, h); break;
            case VisualizerMode.Scope: RenderScope(context, w, h); break;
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
