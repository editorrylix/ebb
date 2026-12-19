using System.Windows;
using System.Windows.Media;
using Earshot.Core.Engine;

namespace Earshot.App.Controls;

/// <summary>
/// A tiny live meter: a handful of rounded bars that breathe with the game's audio and
/// turn to the accent colour while the music is lowered.
/// </summary>
public sealed class LevelBars : FrameworkElement
{
    private const int BarCount = 5;
    private static readonly double[] Shape = { 0.55, 0.8, 1.0, 0.8, 0.55 };

    private readonly double[] _levels = new double[BarCount];
    private readonly Random _random = new();
    private double _lastRender;
    private double _duckMix;

    public LevelBars()
    {
        Loaded += (_, _) => CompositionTarget.Rendering += OnRendering;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnRendering;
    }

    public AdaptiveAudioEngine? Engine { get; set; }

    public static readonly DependencyProperty IdleBrushProperty =
        DependencyProperty.Register(nameof(IdleBrush), typeof(Brush), typeof(LevelBars), new PropertyMetadata(Brushes.White));

    public Brush IdleBrush { get => (Brush)GetValue(IdleBrushProperty); set => SetValue(IdleBrushProperty, value); }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (Engine is null || !IsVisible) return;
        double now = Engine.Now;
        double dt = now - _lastRender;
        if (dt < 1.0 / 40) return;
        _lastRender = now;

        double level = Math.Clamp((Engine.GameLevelDb + 60) / 54, 0, 1);
        for (int i = 0; i < BarCount; i++)
        {
            double target = Math.Max(0.12, level * Shape[i] * (0.7 + _random.NextDouble() * 0.3));
            double rate = target > _levels[i] ? 0.6 : 0.18; // jump up, settle down
            _levels[i] += (target - _levels[i]) * rate;
        }

        double duckTarget = Engine.CurrentDuckDb > 0.5 ? 1 : 0;
        _duckMix += (duckTarget - _duckMix) * 0.2;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;

        double gap = 2.5;
        double bw = (w - gap * (BarCount - 1)) / BarCount;
        var idle = (IdleBrush as SolidColorBrush)?.Color ?? Colors.White;
        var accent = Color.FromRgb(0xA8, 0x96, 0xF5);
        var color = Color.FromArgb(255,
            (byte)(idle.R + (accent.R - idle.R) * _duckMix),
            (byte)(idle.G + (accent.G - idle.G) * _duckMix),
            (byte)(idle.B + (accent.B - idle.B) * _duckMix));
        var brush = new SolidColorBrush(color);
        brush.Freeze();

        for (int i = 0; i < BarCount; i++)
        {
            double bh = Math.Max(bw, _levels[i] * h);
            double x = i * (bw + gap);
            dc.DrawRoundedRectangle(brush, null, new Rect(x, (h - bh) / 2, bw, bh), bw / 2, bw / 2);
        }
    }
}
