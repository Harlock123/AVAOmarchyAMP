using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Controls;

/// <summary>
/// The error dialog's picture: a portable radio that has had enough, with crossed-out eyes for
/// speakers, a bent and sparking aerial, a wisp of smoke, and a badge for what went wrong (a broken
/// padlock for SSL, a warning sign otherwise). Drawn in the theme's colours on a 160 by 130 grid.
/// </summary>
public sealed class ProblemArt : Control
{
    public static readonly StyledProperty<ProblemKind> KindProperty = AvaloniaProperty.Register<ProblemArt, ProblemKind>(nameof(Kind));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<ProblemArt, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<ProblemArt, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> AlarmProperty = AvaloniaProperty.Register<ProblemArt, IBrush?>(nameof(Alarm));
    public static readonly StyledProperty<IBrush?> SparkProperty = AvaloniaProperty.Register<ProblemArt, IBrush?>(nameof(Spark));
    public static readonly StyledProperty<IBrush?> BackdropProperty = AvaloniaProperty.Register<ProblemArt, IBrush?>(nameof(Backdrop));

    static ProblemArt() => AffectsRender<ProblemArt>(KindProperty, StrokeProperty, FillProperty, AlarmProperty, SparkProperty, BackdropProperty);

    public ProblemKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public IBrush? Alarm { get => GetValue(AlarmProperty); set => SetValue(AlarmProperty, value); }
    public IBrush? Spark { get => GetValue(SparkProperty); set => SetValue(SparkProperty, value); }
    public IBrush? Backdrop { get => GetValue(BackdropProperty); set => SetValue(BackdropProperty, value); }

    private readonly DispatcherTimer _timer;
    private double _time;

    public ProblemArt()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => { _time += 0.05; InvalidateVisual(); };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { _timer.Stop(); base.OnDetachedFromVisualTree(e); }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0 || Stroke is not { } stroke || Alarm is not { } alarm) return;
        var fill = Fill ?? Brushes.Transparent;
        var spark = Spark ?? alarm;
        var scale = Math.Min(Bounds.Width / 160, Bounds.Height / 130);
        using var _ = context.PushTransform(Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation((Bounds.Width - 160 * scale) / 2, (Bounds.Height - 130 * scale) / 2));
        Pen Line(IBrush brush, double width) => new(brush, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        // Smoke, rising from the top and fading.
        for (var i = 0; i < 4; i++)
        {
            var age = (_time * 0.35 + i / 4.0) % 1;
            using (context.PushOpacity(0.45 * Math.Sin(age * Math.PI)))
                context.DrawEllipse(null, Line(stroke, 1.5), new Point(48 + Math.Sin(age * 6 + i) * 5, 40 - age * 34), 3 + age * 6, 3 + age * 6);
        }

        // The aerial, snapped half way, with a spark at the break now and then.
        context.DrawLine(Line(stroke, 3), new Point(112, 44), new Point(122, 22));
        Lines(context, Line(stroke, 3), new Point(127, 24), new Point(142, 32), new Point(145, 41));
        context.DrawEllipse(stroke, null, new Point(145, 43), 3, 3);
        if (_time * 1.4 % 1 < 0.6)
        {
            Lines(context, Line(spark, 2), new Point(123, 17), new Point(120, 11), new Point(125, 10), new Point(122, 3));
            Lines(context, Line(spark, 2), new Point(129, 18), new Point(134, 14), new Point(134, 19), new Point(141, 15));
        }

        // The case, tipped over a little, with a shudder every couple of seconds.
        var shudder = _time % 2.4 < 0.3 ? Math.Sin(_time * 70) * 1.5 : 0;
        using (context.PushTransform(Matrix.CreateTranslation(-76, -80) * Matrix.CreateRotation(-0.05) * Matrix.CreateTranslation(76 + shudder, 80)))
        {
            context.DrawRectangle(fill, Line(stroke, 3), new Rect(14, 44, 124, 72), 9, 9);
            foreach (var x in new[] { 44.0, 108.0 })
            {
                context.DrawEllipse(null, Line(stroke, 2), new Point(x, 74), 18, 18);
                using (context.PushOpacity(0.5)) context.DrawEllipse(null, Line(stroke, 1), new Point(x, 74), 13, 13);
                context.DrawLine(Line(alarm, 4), new Point(x - 7, 67), new Point(x + 7, 81));
                context.DrawLine(Line(alarm, 4), new Point(x + 7, 67), new Point(x - 7, 81));
            }
            // The tuning dial, its needle lost.
            for (var i = 0; i < 5; i++) context.DrawLine(Line(stroke, 1), new Point(68 + i * 4, 54), new Point(68 + i * 4, i % 2 == 0 ? 61 : 58));
            // The mouth, turned down.
            var mouth = new StreamGeometry();
            using (var g = mouth.Open())
            {
                g.BeginFigure(new Point(62, 107), false);
                g.QuadraticBezierTo(new Point(76, 93), new Point(90, 107));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, Line(stroke, 3), mouth);
            // A crack down from the lid.
            Lines(context, Line(stroke, 1.5), new Point(28, 45), new Point(33, 52), new Point(27, 57), new Point(31, 63));
        }

        using (context.PushOpacity(0.8 + 0.2 * Math.Sin(_time * 4)))
            if (Kind == ProblemKind.Secure) Padlock(context, alarm, Line(Backdrop ?? fill, 4)); else Warning(context, alarm, Line(Backdrop ?? fill, 4));

        void Padlock(DrawingContext c, IBrush brush, Pen edge)
        {
            var hole = edge.Brush!;
            // The shackle, sprung open and swung to the side.
            using (c.PushTransform(Matrix.CreateTranslation(-126, -98) * Matrix.CreateRotation(-0.5) * Matrix.CreateTranslation(126, 95)))
            {
                var shackle = new StreamGeometry();
                using (var g = shackle.Open())
                {
                    g.BeginFigure(new Point(126, 98), false);
                    g.LineTo(new Point(126, 88));
                    g.ArcTo(new Point(144, 88), new Size(9, 9), 0, false, SweepDirection.Clockwise);
                    g.LineTo(new Point(144, 92));
                    g.EndFigure(false);
                }
                c.DrawGeometry(null, new Pen(hole, 9), shackle);
                c.DrawGeometry(null, Line(brush, 4.5), shackle);
            }
            c.DrawRectangle(brush, edge, new Rect(120, 97, 32, 27), 5, 5);
            c.DrawEllipse(hole, null, new Point(136, 108), 3.5, 3.5);
            c.DrawLine(new Pen(hole, 3), new Point(136, 108), new Point(136, 117));
        }

        void Warning(DrawingContext c, IBrush brush, Pen edge)
        {
            var triangle = new StreamGeometry();
            using (var g = triangle.Open())
            {
                g.BeginFigure(new Point(134, 88), true);
                g.LineTo(new Point(154, 124));
                g.LineTo(new Point(114, 124));
                g.EndFigure(true);
            }
            c.DrawGeometry(brush, new Pen(edge.Brush, 9, lineJoin: PenLineJoin.Round), triangle);
            c.DrawGeometry(brush, Line(brush, 4), triangle);
            c.DrawLine(Line(edge.Brush!, 4), new Point(134, 101), new Point(134, 111));
            c.DrawEllipse(edge.Brush, null, new Point(134, 119), 2.4, 2.4);
        }
    }

    private static void Lines(DrawingContext context, Pen pen, params Point[] points) => context.DrawGeometry(null, pen, new PolylineGeometry(points, false));
}
