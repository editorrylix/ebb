using System.Windows;
using System.Windows.Media;
using Earshot.App.Island;
using Earshot.App.Motion;
using Earshot.App.Services;
using Earshot.Core.Engine;

namespace Earshot.App.Controls;

/// <summary>
/// The hero's live picture of what Ebb is doing: whatever has priority drawn as a row of level bars,
/// and your music as a tinted tide beneath that sinks while the priority app is heard and rises again
/// after. The last few seconds scroll by. Redraws at 20 fps only while something is moving and the
/// window is in front; at rest it is drawn once.
/// </summary>
public sealed class HeroTide : FrameworkElement, IFrameAnimated
{
    private const double WindowSeconds = 10;
    private const double FrameInterval = 1.0 / 20;
    private const double BarStep = 6, BarWidth = 3;

    private readonly List<TimelinePoint> _points = new();
    private IslandController? _controller;
    private Window? _window;
    private bool _scheduled;

    public HeroTide()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.Activated += OnWake;
                _window.StateChanged += OnWake;
            }
            ThemeService.Changed += OnWake;
            Wake();
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null)
            {
                _window.Activated -= OnWake;
                _window.StateChanged -= OnWake;
            }
            ThemeService.Changed -= OnWake;
            FrameTicker.Cancel(this);
            _scheduled = false;
        };
        IsVisibleChanged += (_, _) => Wake();
    }

    public IslandController? Controller
    {
        get => _controller;
        set
        {
            if (_controller is not null) _controller.Changed -= OnWake;
            _controller = value;
            if (value is not null) value.Changed += OnWake;
            Wake();
        }
    }

    private void OnWake(object? sender, EventArgs e) => Wake();

    private bool Live => IsVisible && _window is { IsActive: true } w && w.WindowState != WindowState.Minimized;

    private void Wake()
    {
        if (_scheduled) return;
        _scheduled = true;
        FrameTicker.RequestAfter(this, 0.001);
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        _scheduled = false;
        InvalidateVisual();
        if (!Live || _controller is null) return false;
        var engine = _controller.Engine;
        bool busy = engine.CurrentDuckDb > 0.05 || engine.GameLevelDb > -70 || engine.MusicLevelDb > -70 || _controller.NowPlaying.IsPlaying;
        _scheduled = true;
        // Keep scrolling while anything is heard; otherwise check back now and then.
        FrameTicker.RequestAfter(this, busy ? FrameInterval : 0.75);
        return false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 20) return;
        bool dark = ThemeService.IsDark;
        var ink = dark ? Color.FromArgb(0xE6, 0xF4, 0xF6, 0xFC) : Color.FromArgb(0xD9, 0x16, 0x1A, 0x33);
        var tint = Tint(dark);

        // Fade both ends so the tide drifts in and out of the sky rather than being cut off.
        dc.PushOpacityMask(EdgeFade);
        var engine = _controller?.Engine;
        _points.Clear();
        double now = engine?.Now ?? 0;
        engine?.CopyTimeline(now - WindowSeconds - 0.3, _points);

        double barsY = h * 0.38;
        double musicBase = h * 0.56, sink = h * 0.3;

        // Music tide: a smooth line and a soft fill, sinking with how far the music is down.
        var line = new StreamGeometry();
        var fill = new StreamGeometry();
        int steps = (int)(w / 4);
        using (var l = line.Open())
        using (var f = fill.Open())
        {
            for (int i = 0; i <= steps; i++)
            {
                double x = i * w / steps;
                double t = now - WindowSeconds + WindowSeconds * x / w;
                var p = Sample(t);
                double music = p is { } q && q.MusicLevelDb > -80 ? 1 : (_controller?.NowPlaying.IsPlaying == true ? 1 : 0.35);
                double duck = p?.DuckDb ?? 0;
                double y = musicBase + sink * Math.Clamp(duck / 24, 0, 1) + (1 - music) * 6
                           + Math.Sin(x / 37 + now * 1.3) * 1.6 + Math.Sin(x / 13 - now * 2.1) * 0.7;
                var pt = new Point(x, y);
                if (i == 0)
                {
                    l.BeginFigure(pt, false, false);
                    f.BeginFigure(new Point(0, h), true, true);
                    f.LineTo(pt, false, false);
                }
                else l.LineTo(pt, true, true);
                if (i > 0) f.LineTo(pt, true, true);
            }
            f.LineTo(new Point(w, h), false, false);
        }
        line.Freeze();
        fill.Freeze();
        var fillBrush = new LinearGradientBrush(Color.FromArgb((byte)(dark ? 0x66 : 0x70), tint.R, tint.G, tint.B), Color.FromArgb(0, tint.R, tint.G, tint.B), 90);
        fillBrush.Freeze();
        dc.DrawGeometry(fillBrush, null, fill);
        var pen = new Pen(new SolidColorBrush(tint), 2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);

        // What has priority: level bars while it is heard.
        var inkBrush = new SolidColorBrush(ink);
        inkBrush.Freeze();
        for (double x = 0; x < w; x += BarStep)
        {
            double t = now - WindowSeconds + WindowSeconds * x / w;
            double level = Sample(t) is { } p ? Math.Clamp((p.GameLevelDb + 58) / 46, 0, 1) : 0;
            if (level < 0.02) continue; // only what is heard
            double bh = Math.Max(3, level * h * 0.5);
            dc.DrawRoundedRectangle(inkBrush, null, new Rect(x, barsY - bh / 2, BarWidth, bh), 1.5, 1.5);
        }
        dc.Pop();
    }

    private static readonly Brush EdgeFade = CreateEdgeFade();

    private static Brush CreateEdgeFade()
    {
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, 0), new(Colors.Black, 0.1), new(Colors.Black, 0.9), new(Colors.Transparent, 1),
        }, 0);
        brush.Freeze();
        return brush;
    }

    private TimelinePoint? Sample(double t)
    {
        if (_points.Count == 0) return null;
        // Points are in time order; binary search for the nearest.
        int lo = 0, hi = _points.Count - 1;
        if (t <= _points[0].Time) return t < _points[0].Time - 0.5 ? null : _points[0];
        if (t >= _points[hi].Time) return t > _points[hi].Time + 0.5 ? null : _points[hi];
        while (hi - lo > 1)
        {
            int m = (lo + hi) / 2;
            if (_points[m].Time <= t) lo = m; else hi = m;
        }
        return t - _points[lo].Time < _points[hi].Time - t ? _points[lo] : _points[hi];
    }

    private Color Tint(bool dark)
    {
        var np = _controller?.NowPlaying;
        if (np is { HasTrack: true } && np.Tint != NowPlayingService.DefaultTint)
        {
            // Over pale clouds the album colour needs depth to read; over the night sky, light.
            var (hue, sat, light) = ToHsl(np.Tint);
            sat = Math.Max(sat, 0.55);
            light = dark ? Math.Max(light, 0.68) : Math.Clamp(light, 0.36, 0.48);
            return FromHsl(hue, sat, light);
        }
        return dark ? Color.FromRgb(0x8F, 0xA6, 0xFF) : Color.FromRgb(0xF2, 0x8C, 0x48);
    }

    private static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2;
        if (max - min < 1e-6) return (0, 0, l);
        double d = max - min, s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        static double Channel(double p, double q, double t)
        {
            t = (t % 1 + 1) % 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        return Color.FromRgb((byte)(Channel(p, q, h + 1 / 3.0) * 255), (byte)(Channel(p, q, h) * 255), (byte)(Channel(p, q, h - 1 / 3.0) * 255));
    }
}
