using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Controls;

/// <summary>
/// A Lucide stroke icon (24×24 path data) drawn at any size with a round-capped pen. Parsed
/// geometries are shared, so a list of rows costs one parse per icon.
/// </summary>
public sealed class LineIcon : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(string), typeof(LineIcon), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(LineIcon), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(LineIcon), new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Dictionary<string, Geometry> Cache = new();

    public LineIcon()
    {
        Width = 18;
        Height = 18;
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    public string Data { get => (string)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    /// <summary>Stroke width in the icon's own 24-unit space.</summary>
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(Data) || ActualWidth <= 0) return;
        if (!Cache.TryGetValue(Data, out var geometry))
        {
            geometry = Geometry.Parse(Data);
            geometry.Freeze();
            Cache[Data] = geometry;
        }
        double s = Math.Min(ActualWidth, ActualHeight) / 24;
        var pen = new Pen(Stroke, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.PushTransform(new MatrixTransform(s, 0, 0, s, (ActualWidth - 24 * s) / 2, (ActualHeight - 24 * s) / 2));
        dc.DrawGeometry(null, pen, geometry);
        dc.Pop();
    }
}
