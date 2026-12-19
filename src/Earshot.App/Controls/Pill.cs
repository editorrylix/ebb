using System.Windows;
using System.Windows.Controls;

namespace Earshot.App.Controls;

/// <summary>
/// Makes a Border a true pill (corner radius = half its height) at any size. WPF draws an
/// oversized CornerRadius such as 999 as an ellipse instead of clamping it like CSS does.
/// </summary>
public static class Pill
{
    public static readonly DependencyProperty IsPillProperty =
        DependencyProperty.RegisterAttached("IsPill", typeof(bool), typeof(Pill), new PropertyMetadata(false, OnChanged));

    public static bool GetIsPill(DependencyObject d) => (bool)d.GetValue(IsPillProperty);
    public static void SetIsPill(DependencyObject d, bool value) => d.SetValue(IsPillProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border border) return;
        border.SizeChanged -= OnSizeChanged;
        if (e.NewValue is true)
        {
            border.SizeChanged += OnSizeChanged;
            Apply(border);
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e) => Apply((Border)sender);

    private static void Apply(Border border)
    {
        double h = border.ActualHeight > 0 ? border.ActualHeight : border.Height;
        if (double.IsNaN(h) || h <= 0) return;
        border.CornerRadius = new CornerRadius(h / 2);
    }
}
