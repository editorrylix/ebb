using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Controls;

/// <summary>
/// A small picture of how a preset moves the music: the volume drops by Depth over Attack,
/// stays down for Hold and glides back over Release. Every preset is drawn on the same scale
/// so they can be compared at a glance.
/// </summary>
public sealed class PresetCurve : FrameworkElement
{
    private const double TotalMs = 4200;
    private const double DepthScaleDb = 22;
    private const double LeadMs = 350;

    public static readonly DependencyProperty DepthProperty = Register(nameof(Depth), 12.0);
    public static readonly DependencyProperty AttackProperty = Register(nameof(Attack), 70.0);
    public static readonly DependencyProperty HoldProperty = Register(nameof(Hold), 700.0);
    public static readonly DependencyProperty ReleaseProperty = Register(nameof(Release), 1500.0);
    public static readonly DependencyProperty StrokeProperty =
        DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(PresetCurve),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public PresetCurve()
    {
        EventHandler repaint = (_, _) => InvalidateVisual();
        Loaded += (_, _) => Services.ThemeService.Changed += repaint;
        Unloaded += (_, _) => Services.ThemeService.Changed -= repaint;
    }

    private static DependencyProperty Register(string name, double fallback) =>
        DependencyProperty.Register(name, typeof(double), typeof(PresetCurve),
            new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Depth { get => (double)GetValue(DepthProperty); set => SetValue(DepthProperty, value); }
    public double Attack { get => (double)GetValue(AttackProperty); set => SetValue(AttackProperty, value); }
    public double Hold { get => (double)GetValue(HoldProperty); set => SetValue(HoldProperty, value); }
    public double Release { get => (double)GetValue(ReleaseProperty); set => SetValue(ReleaseProperty, value); }
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 10 || h < 10) return;

        const double pad = 3;
        double top = pad, bottom = h - pad;
        double depthY = top + Math.Clamp(Depth / DepthScaleDb, 0.05, 1) * (bottom - top);
        double X(double ms) => pad + Math.Min(ms, TotalMs) / TotalMs * (w - pad * 2);

        // Shape of the envelope: exponential approach in both directions, like the real engine.
        var points = new List<Point> { new(X(0), top), new(X(LeadMs), top) };
        int steps = 18;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            double k = 1 - Math.Exp(-t * 3);
            points.Add(new Point(X(LeadMs + Attack * t), top + (depthY - top) * k / (1 - Math.Exp(-3))));
        }
        double releaseStart = LeadMs + Attack + Hold;
        points.Add(new Point(X(releaseStart), depthY));
        for (int i = 1; i <= steps * 2; i++)
        {
            double t = i / (double)(steps * 2);
            double k = 1 - Math.Exp(-t * 3);
            points.Add(new Point(X(releaseStart + Release * t), depthY - (depthY - top) * k / (1 - Math.Exp(-3))));
        }
        points.Add(new Point(X(TotalMs), top));

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var c = line.Open())
        using (var a = area.Open())
        {
            c.BeginFigure(points[0], false, false);
            a.BeginFigure(points[0], true, true);
            foreach (var p in points.Skip(1))
            {
                c.LineTo(p, true, true);
                a.LineTo(p, false, true);
            }
        }
        line.Freeze();
        area.Freeze();

        var color = (Stroke as SolidColorBrush)?.Color ?? Services.ThemeService.Color("Accent", Color.FromRgb(0x6E, 0x56, 0xCF));
        var fill = new LinearGradientBrush(Color.FromArgb(0x10, color.R, color.G, color.B), Color.FromArgb(0x38, color.R, color.G, color.B), 90);
        fill.Freeze();
        var basePen = new Pen(new SolidColorBrush(Services.ThemeService.Color("BorderStrong", Color.FromRgb(0xE8, 0xE5, 0xDF))), 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
        basePen.Freeze();
        // Violet into pink across the curve, absolute so the flat start and end still paint.
        Brush stroke = Stroke is SolidColorBrush ? new SolidColorBrush(color) : new LinearGradientBrush(new GradientStopCollection
        {
            new(color, 0),
            new(Color.FromRgb(0xB4, 0x4D, 0xFF), 0.55),
            new(Color.FromRgb(0xFF, 0x4F, 0xA3), 1),
        }, new Point(pad, 0), new Point(Math.Max(pad + 1, w - pad), 0)) { MappingMode = BrushMappingMode.Absolute };
        stroke.Freeze();
        var pen = new Pen(stroke, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();

        dc.DrawLine(basePen, new Point(pad, top + 0.5), new Point(w - pad, top + 0.5));
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, pen, line);
    }
}
