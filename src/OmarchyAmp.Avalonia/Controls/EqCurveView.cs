using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Controls;

/// <summary>
/// The equalizer's real frequency response (the biquads' combined gain, preamp included) from
/// 20 Hz to 20 kHz on a log scale, ±<see cref="Equalizer.MaxDb"/> dB tall, with a 0 dB line.
/// </summary>
public sealed class EqCurveView : Control
{
    public static readonly StyledProperty<EqualizerSettings?> SettingsProperty =
        AvaloniaProperty.Register<EqCurveView, EqualizerSettings?>(nameof(Settings));
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<EqCurveView, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<EqCurveView, IBrush?>(nameof(GridBrush));

    static EqCurveView() => AffectsRender<EqCurveView>(SettingsProperty, StrokeProperty, GridBrushProperty);

    public EqualizerSettings? Settings { get => GetValue(SettingsProperty); set => SetValue(SettingsProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? GridBrush { get => GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        var mid = h / 2;
        var range = Equalizer.MaxDb + 3; // a little headroom so ±12 dB doesn't touch the edges

        if (GridBrush is { } grid)
        {
            context.FillRectangle(grid, new Rect(0, Math.Round(mid), w, 1));
            foreach (var hz in Equalizer.BandHz)
                context.FillRectangle(grid, new Rect(Math.Round(X(hz, w)), 0, 1, h), 0);
        }
        if (Settings is not { } settings || Stroke is not { } stroke) return;

        var points = (int)Math.Max(2, w / 2);
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var g = line.Open())
        using (var a = area.Open())
        {
            a.BeginFigure(new Point(0, mid), true);
            for (var i = 0; i < points; i++)
            {
                var x = i * w / (points - 1);
                var hz = 20 * Math.Pow(1000, x / w);
                var db = Math.Clamp(Equalizer.ResponseDb(settings, hz), -range, range);
                var p = new Point(x, mid - db / range * (mid - 1));
                if (i == 0) g.BeginFigure(p, false); else g.LineTo(p);
                a.LineTo(p);
            }
            a.LineTo(new Point(w, mid));
            a.EndFigure(true);
            g.EndFigure(false);
        }
        using (context.PushOpacity(0.18)) context.DrawGeometry(stroke, null, area);
        context.DrawGeometry(null, new Pen(stroke, 1.5), line);
    }

    private static double X(double hz, double w) => Math.Log(hz / 20) / Math.Log(1000) * w;
}
