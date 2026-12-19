using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Earshot.App.Controls;

/// <summary>A labelled slider row: title, optional colour dot, live value and a short description.</summary>
public sealed class SettingSlider : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(SettingSlider), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingSlider), new PropertyMetadata(null, OnChanged));
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(SettingSlider),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnChanged));
    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(SettingSlider), new PropertyMetadata(0.0));
    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(SettingSlider), new PropertyMetadata(1.0));
    public static readonly DependencyProperty FormatProperty =
        DependencyProperty.Register(nameof(Format), typeof(string), typeof(SettingSlider), new PropertyMetadata("{0:0.00}", OnChanged));
    public static readonly DependencyProperty DotProperty =
        DependencyProperty.Register(nameof(Dot), typeof(Brush), typeof(SettingSlider), new PropertyMetadata(null, OnChanged));
    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(nameof(Step), typeof(double), typeof(SettingSlider), new PropertyMetadata(0.0));

    private readonly TextBlock _value;
    private readonly TextBlock _description;
    private readonly Ellipse _dot;

    public SettingSlider()
    {
        Margin = new Thickness(0, 0, 0, 16);

        var title = new TextBlock { FontSize = 13, FontFamily = (FontFamily)FindResourceSafe("Font.Text"), Foreground = (Brush)FindResourceSafe("Text"), VerticalAlignment = VerticalAlignment.Center };
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Label)) { Source = this });

        _dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _value = new TextBlock
        {
            FontSize = 12.5,
            Foreground = (Brush)FindResourceSafe("Text2"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = (FontFamily)FindResourceSafe("Font.Text"), FontWeight = FontWeights.SemiBold,
        };

        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_value, Dock.Right);
        header.Children.Add(_value);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(_dot);
        left.Children.Add(title);
        header.Children.Add(left);

        var slider = new Slider { Margin = new Thickness(0, 6, 0, 0) };
        slider.SetBinding(RangeBase.MinimumProperty, new System.Windows.Data.Binding(nameof(Minimum)) { Source = this });
        slider.SetBinding(RangeBase.MaximumProperty, new System.Windows.Data.Binding(nameof(Maximum)) { Source = this });
        slider.SetBinding(RangeBase.ValueProperty, new System.Windows.Data.Binding(nameof(Value)) { Source = this, Mode = System.Windows.Data.BindingMode.TwoWay });
        slider.SetBinding(Slider.TickFrequencyProperty, new System.Windows.Data.Binding(nameof(Step)) { Source = this });
        slider.IsSnapToTickEnabled = false;
        slider.ValueChanged += (_, e) =>
        {
            if (Step > 0)
            {
                double snapped = Math.Round(e.NewValue / Step) * Step;
                if (Math.Abs(snapped - e.NewValue) > 1e-9) slider.Value = snapped;
            }
        };

        _description = new TextBlock
        {
            FontSize = 11.5,
            FontFamily = (FontFamily)FindResourceSafe("Font.Text"),
            Foreground = (Brush)FindResourceSafe("Text3"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(slider);
        stack.Children.Add(_description);
        Content = stack;
        Update();
    }

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string? Description { get => (string?)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string Format { get => (string)GetValue(FormatProperty); set => SetValue(FormatProperty, value); }
    public Brush? Dot { get => (Brush?)GetValue(DotProperty); set => SetValue(DotProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((SettingSlider)d).Update();

    private void Update()
    {
        if (_value is null) return;
        _value.Text = string.Format(CultureInfo.CurrentCulture, Format, Value);
        _description.Text = Description;
        _description.Visibility = string.IsNullOrEmpty(Description) ? Visibility.Collapsed : Visibility.Visible;
        _dot.Fill = Dot;
        _dot.Visibility = Dot is null ? Visibility.Collapsed : Visibility.Visible;
        if (Dot is SolidColorBrush b)
            _dot.Effect = null;
    }

    private static object FindResourceSafe(string key) =>
        Application.Current?.TryFindResource(key) ?? (key.StartsWith("Font") ? new FontFamily("Segoe UI") : Brushes.Black);
}

internal static class RangeBase
{
    public static readonly DependencyProperty MinimumProperty = System.Windows.Controls.Primitives.RangeBase.MinimumProperty;
    public static readonly DependencyProperty MaximumProperty = System.Windows.Controls.Primitives.RangeBase.MaximumProperty;
    public static readonly DependencyProperty ValueProperty = System.Windows.Controls.Primitives.RangeBase.ValueProperty;
}
