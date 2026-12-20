using System.Windows;
using System.Windows.Media;
using Earshot.App.Island;
using Earshot.App.Motion;

namespace Earshot.App.Controls;

/// <summary>
/// The dashboard's watery edge: a thin band of light lapping at the inside of the window frame, in
/// the colour of what's playing. At rest it is a still hairline drawn once. While music plays or is
/// stepping aside it swells and ripples with the level, at 30 fps and only while the window is the
/// one in front, so a dashboard left open behind a game costs nothing.
/// </summary>
public sealed class LiquidRim : FrameworkElement, IFrameAnimated
{
    private const double FrameInterval = 1.0 / 30;
    private const double IdlePoll = 0.5;
    private const double Radius = 8; // Windows 11's rounded window corner

    private IslandController? _controller;
    private Window? _window;
    private double _energy, _duck;
    private bool _scheduled;

    public LiquidRim()
    {
        IsHitTestVisible = false;
        Focusable = false;
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.Activated += OnWindowChanged;
                _window.Deactivated += OnWindowChanged;
                _window.StateChanged += OnWindowChanged;
            }
            Wake();
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null)
            {
                _window.Activated -= OnWindowChanged;
                _window.Deactivated -= OnWindowChanged;
                _window.StateChanged -= OnWindowChanged;
            }
            FrameTicker.Cancel(this);
            _scheduled = false;
        };
    }

    public IslandController? Controller
    {
        get => _controller;
        set
        {
            if (_controller is not null) _controller.Changed -= OnControllerChanged;
            _controller = value;
            if (value is not null) value.Changed += OnControllerChanged;
            Wake();
        }
    }

    private void OnControllerChanged(object? sender, EventArgs e) => Wake();
    private void OnWindowChanged(object? sender, EventArgs e) => Wake();

    private bool Live => _window is { IsActive: true, IsVisible: true } w && w.WindowState != WindowState.Minimized
                         && !Services.ThemeService.ReduceMotion && _controller is not null;

    private void Wake()
    {
        if (_scheduled) return;
        _scheduled = true;
        FrameTicker.RequestAfter(this, 0.001);
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        _scheduled = false;
        if (!Live)
        {
            // Settle to the still hairline and sleep until the window comes back to the front.
            if (_energy > 0 || _duck > 0)
            {
                _energy = _duck = 0;
                InvalidateVisual();
            }
            return false;
        }

        var c = _controller!;
        double db = c.Engine.MusicLevelDb;
        double energy = db > -70 ? Math.Clamp((db + 46) / 38, 0, 1) : c.NowPlaying.IsPlaying ? 0.55 : 0;
        double duck = Math.Clamp(c.DuckDb / 18, 0, 1);
        double k = 1 - Math.Exp(-Math.Max(dt, FrameInterval) * 6);
        _energy += (energy - _energy) * k;
        _duck += (duck - _duck) * k;
        if (_energy < 0.004) _energy = energy == 0 ? 0 : _energy;
        if (_duck < 0.004) _duck = duck == 0 ? 0 : _duck;

        bool moving = _energy > 0 || _duck > 0;
        InvalidateVisual();
        _scheduled = true;
        FrameTicker.RequestAfter(this, moving ? FrameInterval : IdlePoll);
        return false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 40) return;
        var frame = new Rect(0, 0, w, h);
        var color = Tint();
        double phase = FrameTicker.Now * 2.4;

        double swell = 0.6 * _energy + _duck;
        if (swell <= 0.001)
        {
            // At rest: a still hairline, the water flat.
            dc.DrawGeometry(Brush(color, 0x30), null, Liquid.Rim(frame, Radius, 1.0, 0, 0));
            return;
        }

        double depth = 1.1 + 2.2 * _energy + 3.0 * _duck;
        double amplitude = 0.4 + 1.0 * _energy + 1.6 * _duck;
        // A soft outer wash, then the brighter water line.
        dc.DrawGeometry(Brush(color, (byte)(0x10 + 0x18 * Math.Min(1, swell))), null, Liquid.Rim(frame, Radius, depth * 1.8, amplitude * 1.25, -phase * 0.8));
        dc.DrawGeometry(Brush(color, (byte)(0x30 + 0x28 * Math.Min(1, swell))), null, Liquid.Rim(frame, Radius, depth, amplitude, phase));
    }

    private Color Tint()
    {
        var c = _controller;
        if (c is not null && c.NowPlaying.HasTrack && c.NowPlaying.IsPlaying) return c.NowPlaying.Tint;
        return (TryFindResource("Accent") as SolidColorBrush)?.Color ?? Color.FromRgb(0x3B, 0x82, 0xF6);
    }

    private static readonly Dictionary<uint, SolidColorBrush> Brushes = new();

    private static SolidColorBrush Brush(Color c, byte alpha)
    {
        uint key = (uint)alpha << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B;
        if (Brushes.TryGetValue(key, out var hit)) return hit;
        if (Brushes.Count > 512) Brushes.Clear();
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return Brushes[key] = brush;
    }
}
