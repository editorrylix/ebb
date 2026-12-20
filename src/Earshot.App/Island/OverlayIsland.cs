using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Earshot.App.Icons;
using Earshot.App.Motion;
using Earshot.App.Services;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;

namespace Earshot.App.Island;

/// <summary>The screen edge the island hangs from, or None while it floats.</summary>
public enum IslandDock { None, Top, Bottom, Left, Right }

/// <summary>
/// The floating island: a black pill at the top of the screen that behaves like a Dynamic Island.
/// It shows music as a mini player (artwork, title, bars tinted from the cover), the game Earshot
/// is listening to, and live ducking with the cue that caused it. Hovering opens it into a player
/// with progress and controls; clicking it opens the dashboard, which morphs out of the pill.
/// </summary>
/// <remarks>
/// Everything is one OnRender drawing. Width, height and corner radius run on independent springs
/// so shape changes overshoot a little and settle, and content crossfades with a slight scale.
/// The element sleeps between changes; only playing music keeps it ticking (24 fps, for the bars).
/// </remarks>
public sealed class OverlayIsland : FrameworkElement, IFrameAnimated
{
    private enum View { None, Music, Game, Ducking, Clutch, Announce, Player, Status }

    private static readonly Color Ink = Color.FromRgb(0x00, 0x00, 0x00);
    private static readonly Color Gray = Color.FromRgb(0x9A, 0x9A, 0xA1);
    private static readonly Color Dim = Color.FromRgb(0x5E, 0x5E, 0x65);
    private static readonly Color Raised = Color.FromRgb(0x1F, 0x1F, 0x22);
    public const double CompactHeight = 38;
    public const double Edge = 12;

    private readonly Spring _w = new(0.44, 0.78, 140);
    private readonly Spring _h = new(0.44, 0.84, CompactHeight);
    private readonly Spring _r = new(0.40, 0.95, CompactHeight / 2);
    private readonly Spring _presence = new(0.40, 0.82);
    private readonly Spring _fade = new(0.30, 1.0, 1);
    private readonly Spring _press = new(0.22, 0.75);
    private readonly Spring _pulse = Springs.Bouncy();
    private readonly TextCache _text = new();
    private readonly Dictionary<uint, SolidColorBrush> _brushes = new();
    private readonly double[] _bars = new double[5];

    private IslandController? _controller;
    private View _view = View.None, _previous = View.None;
    private bool _expanded, _framesRequested;
    private double _hoverSince, _leftAt = double.NegativeInfinity, _suppressUntil;
    private CueEvent? _cue;
    private double _cueAt = double.NegativeInfinity;
    private Rect _pill;
    private Rect _rPrev, _rPlay, _rNext, _rLogo, _rShuffle, _rRepeat, _rSeek, _rHold;
    private string? _pressed;
    private string? _gameIconId;
    private ImageSource? _gameIcon;
    private ImageSource? _glowFor;
    private Drawing? _glow;

    private static ImageSource? _logo;

    public OverlayIsland()
    {
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Animated);
        Cursor = Cursors.Hand;
        Focusable = false;
        Loaded += (_, _) =>
        {
            _text.PixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            Wake();
        };
    }

    /// <summary>Test hook: keep the island open as if the pointer were resting on it.</summary>
    public static bool ForceExpanded { get; set; }

    /// <summary>
    /// The screen edge it hangs from like a notch (concave shoulders melting into that edge), or
    /// <see cref="IslandDock.None"/> to float as a capsule. Content always stays upright.
    /// </summary>
    public IslandDock Dock
    {
        get => _dock;
        set
        {
            if (_dock == value) return;
            _dock = value;
            Wake();
            InvalidateVisual();
        }
    }
    private IslandDock _dock = IslandDock.Top;

    /// <summary>Floating low on a screen: opens upward instead of downward.</summary>
    public bool GrowUp
    {
        get => _growUp;
        set { _growUp = value; InvalidateVisual(); }
    }
    private bool _growUp;

    private bool OnSide => _dock is IslandDock.Left or IslandDock.Right && !_dragging;

    /// <summary>The compact island as an upright tab on a left or right edge.</summary>
    public const double TabWidth = 40, TabHeight = 92;

    /// <summary>The pill is being dragged: carries the cursor in screen DIPs.</summary>
    public event EventHandler<Point>? DragStarted;
    public event EventHandler<Point>? DragMoved;
    public event EventHandler<Point>? DragEnded;

    public bool IsDragging => _dragging;

    /// <summary>The Hold button: hold the music right down (clutch) until pressed again.</summary>
    public event EventHandler? HoldRequested;

    private const double DragThreshold = 5;
    private readonly Spring _notch = new(0.3, 0.9, 1);
    private bool _dragging;
    private Point _downScreen;
    public string OverlayMode { get; set; } = "always";

    public IslandController? Controller
    {
        get => _controller;
        set
        {
            if (_controller is not null)
            {
                _controller.Changed -= OnChanged;
                _controller.KindMayHaveChanged -= OnChanged;
                _controller.Cue -= OnCue;
            }
            _controller = value;
            if (value is not null)
            {
                value.Changed += OnChanged;
                value.KindMayHaveChanged += OnChanged;
                value.Cue += OnCue;
            }
            Wake();
        }
    }

    /// <summary>On screen, appearing, or under the pointer: the window must stay.</summary>
    public bool IsShowing => _presence.Value > 0.01 || _presence.Target > 0 || IsMouseOver;

    /// <summary>The pill was clicked. Carries its rectangle in screen DIPs, for the morph.</summary>
    public event EventHandler<Rect>? OpenRequested;

    /// <summary>Hides the island at once for a while (it has become the morphing window).</summary>
    public void Suppress(double seconds)
    {
        _suppressUntil = FrameTicker.Now + seconds;
        _presence.Snap(0);
        _expanded = false;
        Wake();
        // Come back on our own when the suppression ends: nothing else may change to wake us, and without
        // this the island stayed gone (e.g. after closing the dashboard to the tray).
        FrameTicker.RequestAfter(this, seconds + 0.02);
    }

    private void OnChanged(object? sender, EventArgs e) => Wake();

    private void OnCue(object? sender, CueEvent cue)
    {
        if (cue.Importance < 0.02) return;
        _cue = cue;
        _cueAt = FrameTicker.Now;
        _pulse.Kick(4 + 6 * cue.Importance);
        Wake();
    }

    private void Wake()
    {
        if (_framesRequested) return;
        _framesRequested = true;
        FrameTicker.Request(this);
    }

    // ---------------------------------------------------------------- state

    private View Decide()
    {
        var c = _controller;
        double now = FrameTicker.Now;
        // While the dashboard is in front the island *is* the dashboard: it steps away.
        if (c is null || now < _suppressUntil || OverlayMode == "off" || c.DashboardActive) return View.None;

        // Being carried: stay compact, and never vanish out from under the pointer.
        if (_dragging)
        {
            _expanded = false;
            if (!c.WantsOverlay(OverlayMode) || _view is View.Player or View.Status)
                return c.MusicActive ? View.Music : _view is View.None or View.Player or View.Status ? View.Music : _view;
        }

        if (ForceExpanded || !_dragging && IsMouseOver && now - _hoverSince >= 0.14) _expanded = true;
        else if (!IsMouseOver && _expanded && now - _leftAt >= 0.3) _expanded = false;

        var kind = c.Kind(hosted: false);
        if (_expanded && _view != View.None)
            return c.NowPlaying.HasTrack && c.ShowNowPlaying ? View.Player : View.Status;
        if (!c.WantsOverlay(OverlayMode)) return _dragging ? _view : View.None;
        return kind switch
        {
            IslandKind.Announce => View.Announce,
            IslandKind.Clutch => View.Clutch,
            IslandKind.Ducking => View.Ducking,
            IslandKind.Listening => View.Game,
            IslandKind.Music => View.Music,
            _ => View.None,
        };
    }

    private (double W, double H, double R) Shape(View view)
    {
        // On a side edge the compact states become an upright tab; cards keep their shape.
        if (OnSide && view is View.Music or View.Game or View.Ducking or View.Clutch)
            return (TabWidth, TabHeight, TabWidth / 2);
        switch (view)
        {
            case View.Music:
            {
                double title = TitleText(170).WidthIncludingTrailingWhitespace;
                return (Math.Clamp(6 + 24 + 10 + title + 14 + 26 + 14, 190, 290), CompactHeight, CompactHeight / 2);
            }
            case View.Game:
            {
                double name = _text.Get(_controller?.GameName ?? "", 12.5, TextCache.TextSemi, Colors.White, 160).WidthIncludingTrailingWhitespace;
                return (Math.Clamp(8 + 22 + 10 + name + 14 + 26 + 14, 180, 290), CompactHeight, CompactHeight / 2);
            }
            case View.Ducking: return (108, CompactHeight, CompactHeight / 2);
            case View.Clutch: return (250, CompactHeight, CompactHeight / 2);
            case View.Announce:
            {
                var a = _controller?.Announcement;
                double tw = a is null ? 120 : Math.Max(
                    _text.Get(a.Title, 14, TextCache.TextSemi, Colors.White, 300).WidthIncludingTrailingWhitespace,
                    _text.Get(a.Subtitle, 12, TextCache.Text, Gray, 300).WidthIncludingTrailingWhitespace);
                return (Math.Clamp(13 + 38 + 12 + tw + 22, 250, 400), 64, 26);
            }
            case View.Player: return (380, 216, 36);
            case View.Status: return (348, 124, 32);
            default: return (140, CompactHeight, CompactHeight / 2);
        }
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        var target = Decide();
        if (target == View.None)
        {
            _presence.Target = 0;
        }
        else
        {
            if (target != _view)
            {
                _previous = _presence.Value < 0.05 ? View.None : _view;
                _view = target;
                _fade.Snap(0);
                _fade.Target = 1;
            }
            _presence.Target = 1;
            var (w, h, r) = Shape(_view);
            _w.Target = w;
            _h.Target = h;
            _r.Target = r;
            if (_presence.Value < 0.02)
            {
                // Appearing: start as a small pill of the right proportions rather than morphing from the last shape.
                _w.Snap(Math.Max(90, w * 0.6));
                _h.Snap(CompactHeight);
                _r.Snap(CompactHeight / 2);
            }
        }

        bool moving = false;
        moving |= _w.Step(dt);
        moving |= _h.Step(dt);
        moving |= _r.Step(dt);
        moving |= _presence.Step(dt);
        moving |= _fade.Step(dt);
        moving |= _press.Step(dt);
        moving |= _pulse.Step(dt);
        _notch.Target = _dock != IslandDock.None && !_dragging ? 1 : 0;
        moving |= _notch.Step(dt);

        if (_presence.Value <= 0.001 && _presence.Target == 0) _view = _previous = View.None;

        bool bars = _view is View.Music or View.Game or View.Player;
        if (bars) moving |= StepBars(dt);

        InvalidateVisual();
        if (moving) return true;

        _framesRequested = false;
        if (_view == View.None) return false;
        double now = FrameTicker.Now;
        double next = bars && AudioActive() ? 1.0 / 24
            : _view is View.Player ? 0.5
            : IsMouseOver || _expanded ? 0.1
            : _view is View.Ducking or View.Clutch or View.Game ? 0.25
            : 0.5;
        if (IsMouseOver && !_expanded) next = Math.Min(next, Math.Max(0.02, 0.14 - (now - _hoverSince)));
        FrameTicker.RequestAfter(this, next);
        _framesRequested = true;
        return false;
    }

    // ---------------------------------------------------------------- live bars

    private bool AudioActive()
    {
        var c = _controller;
        if (c is null) return false;
        if (_view == View.Game) return c.Engine.GameLevelDb > -60 || c.NowPlaying.IsPlaying;
        return c.NowPlaying.IsPlaying || c.Engine.MusicLevelDb > -60;
    }

    /// <summary>0..1 loudness for the bars: the real music meter when Earshot has one, else a gentle stand-in.</summary>
    private double Level()
    {
        var c = _controller!;
        if (_view == View.Game && !c.NowPlaying.IsPlaying)
            return Math.Clamp((c.Engine.GameLevelDb + 50) / 42, 0, 1);
        double db = c.Engine.MusicLevelDb;
        if (db > -70) return Math.Clamp((db + 46) / 38, 0, 1);
        return c.NowPlaying.IsPlaying ? 0.72 : 0;
    }

    private bool StepBars(double dt)
    {
        if (_controller is null) return false;
        double t = FrameTicker.Now, level = Level();
        double k = 1 - Math.Exp(-dt * 16);
        bool moving = false;
        for (int i = 0; i < _bars.Length; i++)
        {
            double n = 0.5 + 0.5 * Math.Sin(t * (5.1 + i * 1.7) + i * 2.1) * (0.6 + 0.4 * Math.Sin(t * (2.3 + i * 0.9) + i));
            double target = level <= 0 ? 0 : level * (0.3 + 0.7 * n);
            double before = _bars[i];
            _bars[i] += (target - _bars[i]) * k;
            if (Math.Abs(_bars[i] - before) > 0.002) moving = true;
        }
        return moving && level <= 0; // while audible the 24 fps timer drives frames; settling to rest needs a few more
    }

    private void DrawBars(DrawingContext dc, double right, double cy, double height, Color color)
    {
        const double bw = 3, gap = 2.6;
        var brush = B(color);
        for (int i = _bars.Length - 1, n = 0; i >= 0; i--, n++)
        {
            double h = 3 + (height - 3) * _bars[i];
            double x = right - bw - n * (bw + gap);
            dc.DrawRoundedRectangle(brush, null, new Rect(x, cy - h / 2, bw, h), bw / 2, bw / 2);
        }
    }

    // ---------------------------------------------------------------- drawing

    protected override void OnRender(DrawingContext dc)
    {
        double p = _presence.Value;
        if (p < 0.004 || _view == View.None) return;

        double w = _w.Value, h = _h.Value, r = Math.Min(_r.Value, Math.Min(w, h) / 2);
        double W = ActualWidth, H = ActualHeight, cx = W / 2, cy = H / 2;
        // Docked, it hangs from its screen edge like a notch; floating, it is a capsule that opens downward
        // (or upward when low on a screen). The notch blends in and out as it is picked up and set down,
        // and the pill never moves inside the window while it does, so nothing hops.
        double n = Math.Clamp(_notch.Value, 0, 1);
        var dock = _dragging ? IslandDock.None : _dock;
        Point origin;
        switch (dock)
        {
            case IslandDock.Bottom: _pill = new Rect(cx - w / 2, H - h, w, h); origin = new Point(cx, H); break;
            case IslandDock.Left: _pill = new Rect(0, cy - h / 2, w, h); origin = new Point(0, cy); break;
            case IslandDock.Right: _pill = new Rect(W - w, cy - h / 2, w, h); origin = new Point(W, cy); break;
            case IslandDock.None when _growUp: _pill = new Rect(cx - w / 2, H - Edge - h, w, h); origin = new Point(cx, H - Edge); break;
            default: _pill = new Rect(cx - w / 2, 0, w, h); origin = new Point(cx, 0); break;
        }

        double bump = _pulse.Value * 0.006;
        double lift = _dragging ? 1.04 : 1;
        double scale = (0.6 + 0.4 * Math.Min(1, p)) * (1 - 0.03 * _press.Value) * (1 + bump) * lift;
        dc.PushTransform(new ScaleTransform(scale, scale, origin.X, origin.Y));
        dc.PushOpacity(Math.Clamp(p * 1.5, 0, 1));

        var shape = Shape(_pill, r, n, Ripple(), FrameTicker.Now * 3.2, dock == IslandDock.None ? IslandDock.Top : dock);
        // Soft contact shadow so the island separates from light windows; cheap stacked fills, no effect.
        // Anything past the docked edge is outside the window, so it simply isn't drawn.
        for (int i = 3; i >= 1; i--)
        {
            var sh = _pill;
            sh.Inflate(i * 2.2, i * 2.2);
            sh.Offset(0, 2 + i * 1.6);
            if (_dragging) sh.Offset(0, 3); // carried: the shadow falls a little further
            dc.DrawRoundedRectangle(B(Color.FromArgb((byte)(18 / i), 0, 0, 0)), null, sh, r + i * 2.2, r + i * 2.2);
        }
        dc.DrawGeometry(B(Ink), null, shape);

        dc.PushClip(new RectangleGeometry(_pill, r, r));
        double f = _fade.Value;
        if (_previous != View.None && f < 0.4) DrawLayer(dc, _previous, 1 - f / 0.4, out _);
        DrawLayer(dc, _view, _previous == View.None ? Math.Clamp(f * 1.4, 0, 1) : Math.Clamp((f - 0.22) / 0.78, 0, 1), out _);
        dc.Pop();

        dc.Pop();
        dc.Pop();
    }

    /// <summary>
    /// The island outline. As a notch: flat against the top edge with concave shoulders flowing into
    /// the screen edge. Floating: a capsule. Either way the bottom edge is liquid: while sound plays
    /// it ripples and swells with the level, calm at the corners and liveliest in the middle.
    /// </summary>
    private static Geometry Shape(Rect actual, double r, double notchAmount, double amp, double phase, IslandDock edge)
    {
        // Built in one canonical frame, hanging from the top (flat edge at y = 0, liquid edge at the bottom),
        // then mapped onto the edge it is docked to. Sideways the frame is transposed, so the outline turns
        // while the content drawn inside stays upright.
        bool sideways = edge is IslandDock.Left or IslandDock.Right;
        var s = new Rect(0, 0, sideways ? actual.Height : actual.Width, sideways ? actual.Width : actual.Height);
        // notchAmount 1 = full notch shoulders, 0 = capsule. Through 0.5 both are square-cornered, so the
        // blend is continuous: shoulders shrink to nothing, then the corners round off.
        bool notch = notchAmount >= 0.5;
        double f = notch ? Math.Min(10, s.Height / 3) * (2 * notchAmount - 1) : 0;
        double rt = notch ? 0 : r * (1 - 2 * notchAmount);
        var g = new StreamGeometry
        {
            Transform = edge switch
            {
                IslandDock.Bottom => new MatrixTransform(1, 0, 0, -1, actual.Left, actual.Bottom),
                IslandDock.Left => new MatrixTransform(0, 1, 1, 0, actual.Left, actual.Top),
                IslandDock.Right => new MatrixTransform(0, 1, -1, 0, actual.Right, actual.Top),
                _ => new MatrixTransform(1, 0, 0, 1, actual.Left, actual.Top),
            },
        };
        using (var c = g.Open())
        {
            double x = s.Left, right = s.Right, top = s.Top, b = s.Bottom;
            if (notch)
            {
                c.BeginFigure(new Point(x - f, top - 1), true, true);
                c.LineTo(new Point(x - f, top), false, false);
                c.ArcTo(new Point(x, top + f), new Size(f, f), 0, false, SweepDirection.Clockwise, false, false);
            }
            else
            {
                c.BeginFigure(new Point(x + rt, top), true, true);
                c.ArcTo(new Point(x, top + rt), new Size(rt, rt), 0, false, SweepDirection.Counterclockwise, false, false);
            }
            c.LineTo(new Point(x, b - r), false, false);
            c.ArcTo(new Point(x + r, b), new Size(r, r), 0, false, SweepDirection.Counterclockwise, false, false);

            double x0 = x + r, x1 = right - r;
            if (amp > 0.05 && x1 - x0 > 12)
            {
                for (double px = x0 + 2; px < x1; px += 2)
                {
                    double u = (px - x0) / (x1 - x0);
                    double env = Math.Pow(Math.Sin(Math.PI * u), 1.4);
                    // Two drifting swells make it read as liquid rather than a sine wave.
                    double wave = 0.72 * Math.Sin(px / 15 - phase) + 0.28 * Math.Sin(px / 7.5 + phase * 1.3);
                    c.LineTo(new Point(px, b + amp * env * (0.55 + 0.45 * wave)), true, true);
                }
            }
            c.LineTo(new Point(x1, b), true, true);
            c.ArcTo(new Point(right, b - r), new Size(r, r), 0, false, SweepDirection.Counterclockwise, false, false);
            if (notch)
            {
                c.LineTo(new Point(right, top + f), false, false);
                c.ArcTo(new Point(right + f, top), new Size(f, f), 0, false, SweepDirection.Clockwise, false, false);
                c.LineTo(new Point(right + f, top - 1), false, false);
            }
            else
            {
                c.LineTo(new Point(right, top + rt), false, false);
                c.ArcTo(new Point(right - rt, top), new Size(rt, rt), 0, false, SweepDirection.Counterclockwise, false, false);
            }
        }
        g.Freeze();
        return g;
    }

    /// <summary>How far the liquid edge swells right now (px), from the live bars.</summary>
    private double Ripple()
    {
        if (_view is not (View.Music or View.Game or View.Player)) return 0;
        double level = 0;
        foreach (var v in _bars) level += v;
        level /= _bars.Length;
        return level <= 0.01 ? 0 : (_view == View.Player ? 1.8 : 1.2) + level * (_view == View.Player ? 3.0 : 2.2);
    }
    private void DrawLayer(DrawingContext dc, View view, double alpha, out bool drawn)
    {
        drawn = false;
        if (alpha <= 0.01) return;
        drawn = true;
        double s = 0.94 + 0.06 * alpha;
        dc.PushOpacity(alpha);
        dc.PushTransform(new ScaleTransform(s, s, _pill.Left + _pill.Width / 2, _pill.Top + _pill.Height / 2));
        if (OnSide && view is View.Music or View.Game or View.Ducking or View.Clutch)
        {
            DrawTab(dc, view);
            dc.Pop();
            dc.Pop();
            return;
        }
        switch (view)
        {
            case View.Music: DrawMusic(dc); break;
            case View.Game: DrawGame(dc); break;
            case View.Ducking: DrawDucking(dc); break;
            case View.Clutch: DrawClutch(dc); break;
            case View.Announce: DrawAnnounce(dc); break;
            case View.Player: DrawPlayer(dc); break;
            case View.Status: DrawStatus(dc); break;
        }
        dc.Pop();
        dc.Pop();
    }

    private FormattedText TitleText(double max) =>
        _text.Get(_controller?.NowPlaying.Title ?? "", 12.5, TextCache.TextSemi, Colors.White, max);

    private Color Tint => _controller?.NowPlaying.Tint ?? NowPlayingService.DefaultTint;

    private void DrawMusic(DrawingContext dc)
    {
        var s = _pill;
        double cy = s.Top + s.Height / 2;
        var art = new Rect(s.Left + 6, cy - 12, 24, 24);
        DrawArt(dc, art, 12);
        double maxTitle = s.Right - 14 - 26 - 12 - (art.Right + 10);
        if (maxTitle > 20)
        {
            var title = TitleText(Math.Min(170, maxTitle));
            dc.DrawText(title, new Point(art.Right + 10, cy - title.Height / 2));
        }
        DrawBars(dc, s.Right - 14, cy, 16, Tint);
    }

    private void DrawGame(DrawingContext dc)
    {
        var c = _controller!;
        var s = _pill;
        double cy = s.Top + s.Height / 2;
        var icon = new Rect(s.Left + 8, cy - 11, 22, 22);
        DrawImageTile(dc, GameIcon() ?? Logo, icon, 6);
        var name = _text.Get(c.GameName, 12.5, TextCache.TextSemi, Colors.White, Math.Max(10, Math.Min(160, s.Right - 54 - icon.Right - 10)));
        dc.DrawText(name, new Point(icon.Right + 10, cy - name.Height / 2));
        var color = c.NowPlaying.IsPlaying ? Tint : IslandController.Green;
        DrawBars(dc, s.Right - 14, cy, 15, color);
    }

    private void DrawDucking(DrawingContext dc)
    {
        var c = _controller!;
        var s = _pill;
        double cy = s.Top + s.Height / 2;
        // Deliberately wordless: what has priority on the left, how far the music has stepped back on the
        // right. Hovering opens the full card with names and numbers.
        bool recent = c.InGame && _cue.HasValue && FrameTicker.Now - _cueAt < 3;
        var category = _cue?.Category ?? CueCategory.Footstep;
        var color = recent ? IslandController.CueColor(category) : Colors.White;

        var left = new Point(s.Left + 8 + 11, cy);
        if (!c.InGame && GameIcon() is { } appIcon)
            DrawImageTile(dc, appIcon, new Rect(left.X - 11, cy - 11, 22, 22), 6);
        else
            IconGeometry.Draw(dc, recent ? IslandController.CueIcon(category) : Lucide.Volume1, left, 16, B(color), 2.1);

        // The arc: a thin ring that fills as the music goes down, in the cue's colour.
        var centre = new Point(s.Right - 8 - 11, cy);
        const double radius = 8.5;
        dc.DrawEllipse(null, Pen(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 2.2), centre, radius, radius);
        double fraction = Math.Clamp(c.DuckDb / 24, 0.04, 0.999);
        dc.DrawGeometry(null, Pen(color, 2.2), Arc(centre, radius, fraction));
        IconGeometry.Draw(dc, Lucide.Music, centre, 8.5, B(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)), 2.2);
    }

    /// <summary>A clockwise arc from twelve o'clock covering <paramref name="fraction"/> of the circle.</summary>
    private static StreamGeometry Arc(Point centre, double radius, double fraction)
    {
        double angle = fraction * 2 * Math.PI;
        var start = new Point(centre.X, centre.Y - radius);
        var end = new Point(centre.X + radius * Math.Sin(angle), centre.Y - radius * Math.Cos(angle));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static readonly Dictionary<(Color, double), Pen> Pens = new();

    private static Pen Pen(Color color, double width)
    {
        if (Pens.TryGetValue((color, width), out var hit)) return hit;
        if (Pens.Count > 128) Pens.Clear();
        var pen = new Pen(new SolidColorBrush(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return Pens[(color, width)] = pen;
    }

    private void DrawClutch(DrawingContext dc)
    {
        var c = _controller!;
        var s = _pill;
        double cy = s.Top + s.Height / 2;
        var dot = new Point(s.Left + 6 + 12, cy);
        dc.DrawEllipse(B(Color.FromArgb(0x33, 0xFF, 0x45, 0x3A)), null, dot, 12, 12);
        IconGeometry.Draw(dc, Lucide.Lock, dot, 13, B(IslandController.Red), 2.2);
        var text = _text.Get("Clutch", 12.5, TextCache.TextSemi, Colors.White);
        dc.DrawText(text, new Point(dot.X + 20, cy - text.Height / 2));
        var db = _text.Get($"Music \u2212{c.DuckDb:0} dB", 12.5, TextCache.Text, Gray);
        dc.DrawText(db, new Point(s.Right - 16 - db.Width, cy - db.Height / 2));
    }

    private void DrawAnnounce(DrawingContext dc)
    {
        if (_controller?.Announcement is not { } a) return;
        var s = _pill;
        var tile = new Rect(s.Left + 13, s.Top + (s.Height - 38) / 2, 38, 38);
        dc.DrawEllipse(B(Color.FromArgb(0x2E, a.Tint.R, a.Tint.G, a.Tint.B)), null, Center(tile), 19, 19);
        IconGeometry.Draw(dc, a.Icon, new Point(tile.Left + 19, tile.Top + 19), 18, B(a.Tint), 2);
        double x = tile.Right + 12, max = Math.Max(10, s.Right - 20 - x);
        var title = _text.Get(a.Title, 14, TextCache.TextSemi, Colors.White, max);
        var sub = _text.Get(a.Subtitle, 12, TextCache.Text, Gray, max);
        double y = s.Top + (s.Height - title.Height - sub.Height - 1) / 2;
        dc.DrawText(title, new Point(x, y));
        dc.DrawText(sub, new Point(x, y + title.Height + 1));
    }

    private void DrawPlayer(DrawingContext dc)
    {
        var c = _controller!;
        var np = c.NowPlaying;
        var s = _pill;
        double L = s.Left + 22, R = s.Right - 22, T = s.Top, mid = s.Left + s.Width / 2;

        // The cover's colours bloom softly behind it: the artwork shrunk to a few pixels and stretched.
        if (np.Artwork is BitmapSource art && Glow(art) is { } glow)
        {
            var area = new Rect(s.Left - 40, T - 40, 260, 180);
            dc.PushTransform(new MatrixTransform(area.Width, 0, 0, area.Height, area.Left, area.Top));
            dc.PushOpacity(0.5);
            dc.PushOpacityMask(GlowMask);
            dc.DrawDrawing(glow);
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        // ── Track: cover, title and artist on the left; the app it plays in and its live level on the right.
        var cover = new Rect(L, T + 20, 60, 60);
        DrawArt(dc, cover, 16);
        double tx = cover.Right + 14, tmax = Math.Max(20, R - 34 - tx);
        var title = _text.Get(np.Title ?? "", 15.5, TextCache.TextSemi, Colors.White, tmax);
        var artist = _text.Get(np.Artist ?? "", 13, TextCache.Text, Gray, tmax);
        double ty = cover.Top + (cover.Height - title.Height - artist.Height - 2) / 2;
        dc.DrawText(title, new Point(tx, ty));
        dc.DrawText(artist, new Point(tx, ty + title.Height + 2));
        if (np.SourceIcon is { } src) DrawImageTile(dc, src, new Rect(R - 20, cover.Top + 4, 20, 20), 5);
        DrawBars(dc, R, cover.Bottom - 14, 16, Tint);

        // ── Ebb: how loud the music is and why, plus a one-tap hold (clutch).
        double ey = T + 102;
        var (line, why) = EbbLine(c);
        IconGeometry.Draw(dc, c.DuckDb >= 0.75 ? Lucide.Volume1 : Lucide.Volume2, new Point(L + 7, ey), 14, B(Gray), 2);
        _rHold = new Rect(R - 64, ey - 13, 64, 26);
        var lineText = _text.Get(line, 12, TextCache.TextSemi, Colors.White);
        var whyText = _text.Get(why, 12, TextCache.Text, Gray, Math.Max(10, _rHold.Left - 10 - (L + 22 + lineText.Width + 6)));
        dc.DrawText(lineText, new Point(L + 22, ey - lineText.Height / 2));
        dc.DrawText(whyText, new Point(L + 22 + lineText.Width + 6, ey - whyText.Height / 2));
        bool held = c.Clutch;
        var holdFill = held ? Color.FromArgb(0x38, 0xFF, 0x45, 0x3A) : Color.FromArgb(IsOver(_rHold) ? (byte)0x2A : (byte)0x1A, 0xFF, 0xFF, 0xFF);
        dc.DrawRoundedRectangle(B(holdFill), null, _rHold, 13, 13);
        var holdColor = held ? IslandController.Red : Colors.White;
        IconGeometry.Draw(dc, held ? Lucide.Lock : Lucide.LockOpen, new Point(_rHold.Left + 17, ey), 12, B(holdColor), 2.2);
        var holdText = _text.Get("Hold", 12, TextCache.TextSemi, holdColor);
        dc.DrawText(holdText, new Point(_rHold.Left + 28, ey - holdText.Height / 2));

        // ── Progress: click anywhere on it to jump; the times sit together at the end.
        double py = T + 134;
        var pos = np.Position;
        var dur = np.Duration;
        var times = _text.Get(dur > TimeSpan.Zero ? $"{Time(pos)} / {Time(dur)}" : "", 11.5, TextCache.Text, Gray);
        double barRight = R - (times.Width > 0 ? times.Width + 12 : 0);
        bool seekHover = np.CanSeek && IsOver(_rSeek);
        double thick = seekHover || _pressed == "seek" ? 6 : 4;
        var track = new Rect(L, py - thick / 2, Math.Max(10, barRight - L), thick);
        _rSeek = np.CanSeek && dur > TimeSpan.Zero ? new Rect(track.Left - 4, py - 10, track.Width + 8, 20) : Rect.Empty;
        dc.DrawRoundedRectangle(B(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), null, track, thick / 2, thick / 2);
        double frac = dur > TimeSpan.Zero ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0, 1) : 0;
        if (frac > 0) dc.DrawRoundedRectangle(B(Tint), null, new Rect(L, track.Top, Math.Max(thick, track.Width * frac), thick), thick / 2, thick / 2);
        if (seekHover) dc.DrawEllipse(B(Colors.White), null, new Point(L + track.Width * frac, py), 6, 6);
        dc.DrawText(times, new Point(R - times.Width, py - times.Height / 2));

        // ── Controls: shuffle · previous · play · next · repeat (the outer two only when the player supports them).
        double cy = T + 178;
        _rPrev = new Rect(mid - 70 - 20, cy - 20, 40, 40);
        _rPlay = new Rect(mid - 23, cy - 23, 46, 46);
        _rNext = new Rect(mid + 70 - 20, cy - 20, 40, 40);
        _rShuffle = np.CanShuffle ? new Rect(L - 8, cy - 18, 36, 36) : Rect.Empty;
        _rRepeat = np.CanRepeat ? new Rect(R - 28, cy - 18, 36, 36) : Rect.Empty;
        DrawButtonBack(dc, _rPrev, "prev");
        DrawButtonBack(dc, _rNext, "next");
        double grow = _pressed == "play" ? 0.92 : IsOver(_rPlay) ? 1.05 : 1;
        dc.DrawEllipse(B(Colors.White), null, Center(_rPlay), 22 * grow, 22 * grow);
        var white = B(Colors.White);
        IconGeometry.Fill(dc, Lucide.SkipBack, Center(_rPrev), 20, white);
        var playCenter = Center(_rPlay);
        if (!np.IsPlaying) playCenter.X += 1.5; // optical centre of the triangle
        IconGeometry.Fill(dc, np.IsPlaying ? Lucide.Pause : Lucide.Play, playCenter, 19, B(Ink));
        IconGeometry.Fill(dc, Lucide.SkipForward, Center(_rNext), 20, white);
        if (!_rShuffle.IsEmpty) DrawToggle(dc, _rShuffle, "shuffle", Lucide.Shuffle, np.Shuffle, false);
        if (!_rRepeat.IsEmpty) DrawToggle(dc, _rRepeat, "repeat", np.Repeat == RepeatMode.Track ? Lucide.Repeat1 : Lucide.Repeat, np.Repeat != RepeatMode.Off, false);
    }

    /// <summary>
    /// The compact island docked on a left or right edge: an upright tab with the subject on top
    /// (cover, game, or what has priority) and its live state beneath (level bars, or the dip arc).
    /// Wordless, like the compact pill; hover opens the full card.
    /// </summary>
    private void DrawTab(DrawingContext dc, View view)
    {
        var c = _controller!;
        var s = _pill;
        double cx = s.Left + s.Width / 2;
        var top = new Rect(cx - 12, s.Top + 12, 24, 24);
        double by = s.Bottom - 24;
        switch (view)
        {
            case View.Music:
                DrawArt(dc, top, 7);
                DrawBars(dc, cx + BarsWidth / 2, by, 16, Tint);
                break;
            case View.Game:
                DrawImageTile(dc, GameIcon() ?? Logo, top, 6);
                DrawBars(dc, cx + BarsWidth / 2, by, 16, c.NowPlaying.IsPlaying ? Tint : IslandController.Green);
                break;
            case View.Ducking:
            {
                bool recent = c.InGame && _cue.HasValue && FrameTicker.Now - _cueAt < 3;
                var color = recent ? IslandController.CueColor(_cue!.Value.Category) : Colors.White;
                if (!c.InGame && GameIcon() is { } app) DrawImageTile(dc, app, top, 6);
                else IconGeometry.Draw(dc, recent ? IslandController.CueIcon(_cue!.Value.Category) : Lucide.Volume1, Center(top), 16, B(color), 2.1);
                var centre = new Point(cx, by);
                dc.DrawEllipse(null, Pen(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 2.2), centre, 8.5, 8.5);
                dc.DrawGeometry(null, Pen(color, 2.2), Arc(centre, 8.5, Math.Clamp(c.DuckDb / 24, 0.04, 0.999)));
                break;
            }
            case View.Clutch:
                IconGeometry.Draw(dc, Lucide.Lock, Center(top), 15, B(IslandController.Red), 2.2);
                dc.DrawEllipse(null, Pen(IslandController.Red, 2.2), new Point(cx, by), 8.5, 8.5);
                break;
        }
    }

    private double BarsWidth => _bars.Length * 3 + (_bars.Length - 1) * 2.6;

    /// <summary>A secondary control: grey when off, the cover's colour with a small dot beneath when on.</summary>
    private void DrawToggle(DrawingContext dc, Rect r, string id, string icon, bool on, bool _)
    {
        DrawButtonBack(dc, r, id);
        var color = on ? Tint : Color.FromArgb(0x9A, 0xFF, 0xFF, 0xFF);
        IconGeometry.Draw(dc, icon, Center(r), 16, B(color), 2);
        if (on) dc.DrawEllipse(B(color), null, new Point(r.Left + r.Width / 2, r.Bottom - 5), 1.6, 1.6);
    }

    /// <summary>"Music at 62%" and why: what has priority right now.</summary>
    private static (string Line, string Why) EbbLine(IslandController c)
    {
        double duck = c.DuckDb;
        if (c.Clutch) return ($"Music at {Percent(duck)}", "held down");
        if (!c.Enabled) return ("Music untouched", "Ebb is paused");
        if (duck < 0.75)
            return ("Music at full volume", c.State == Earshot.Core.Engine.EngineState.Listening ? $"\u00B7 {c.GameName} in front" : "");
        string who = c.InGame ? c.GameName : c.CallName ?? (c.GameName.Length > 0 ? c.GameName : "something");
        return ($"Music at {Percent(duck)}", $"\u00B7 {who} has priority");
    }

    private static string Percent(double duckDb) => $"{Math.Pow(10, -duckDb / 20) * 100:0}%";

    private bool IsOver(Rect r) => IsMouseOver && r.Contains(Mouse.GetPosition(this));

    private Drawing? Glow(BitmapSource art)
    {
        if (ReferenceEquals(_glowFor, art)) return _glow;
        _glowFor = art;
        _glow = null;
        try
        {
            var tiny = new TransformedBitmap(art, new ScaleTransform(6.0 / art.PixelWidth, 6.0 / art.PixelHeight));
            tiny.Freeze();
            var group = new DrawingGroup();
            group.Children.Add(new ImageDrawing(tiny, new Rect(0, 0, 1, 1)));
            RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.Linear);
            group.Freeze();
            _glow = group;
        }
        catch (Exception) { }
        return _glow;
    }

    private static readonly Brush GlowMask = Freeze(new RadialGradientBrush(
        new GradientStopCollection { new(Color.FromArgb(0xFF, 0, 0, 0), 0), new(Color.FromArgb(0x70, 0, 0, 0), 0.55), new(Color.FromArgb(0, 0, 0, 0), 1) })
    {
        Center = new Point(0.5, 0.38), GradientOrigin = new Point(0.5, 0.38), RadiusX = 0.5, RadiusY = 0.62,
    });
    private void DrawStatus(DrawingContext dc)
    {
        var c = _controller!;
        var s = _pill;
        double L = s.Left + 20, R = s.Right - 20, T = s.Top;
        bool listening = c.Enabled && c.State == EngineState.Listening && !c.Clutch;
        var icon = new Rect(L, T + 20, 42, 42);
        DrawImageTile(dc, listening ? GameIcon() ?? Logo : Logo, icon, 11);

        string title = listening ? c.GameName : c.Clutch ? "Clutch mode" : c.Enabled ? "Earshot" : "Earshot is paused";
        string sub = listening
            ? (c.InGame ? $"Game mode \u00B7 {c.PresetName}" : c.CallName is { } call ? $"In front \u00B7 {call} on call" : "In front \u00B7 has priority")
            : c.Enabled ? (c.CallName is { } onCall ? $"Listening to {onCall}" : "Waiting for something that matters")
            : "Music plays untouched";
        double tx = icon.Right + 14, tmax = Math.Max(10, R - tx);
        var t1 = _text.Get(title, 15, TextCache.TextSemi, Colors.White, tmax);
        var t2 = _text.Get(sub, 12.5, TextCache.Text, Gray, tmax);
        double ty = icon.Top + (icon.Height - t1.Height - t2.Height - 2) / 2;
        dc.DrawText(t1, new Point(tx, ty));
        dc.DrawText(t2, new Point(tx, ty + t1.Height + 2));

        // Music level meter: how far Earshot has the music down right now.
        double my = T + 92;
        double duck = c.DuckDb;
        IconGeometry.Draw(dc, duck >= 0.75 ? Lucide.Volume1 : Lucide.Volume2, new Point(L + 8, my), 15, B(Gray), 2);
        var label = _text.Get(duck >= 0.75 ? $"\u2212{duck:0} dB" : "Full", 11.5, TextCache.TextSemi, Gray);
        dc.DrawText(label, new Point(R - label.Width, my - label.Height / 2));
        double bx = L + 26, bw = R - label.Width - 12 - bx;
        dc.DrawRoundedRectangle(B(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), null, new Rect(bx, my - 2.5, Math.Max(0, bw), 5), 2.5, 2.5);
        double frac = Math.Clamp(1 - duck / 30, 0.04, 1);
        var fill = duck >= 0.75 ? (_cue is { } cue && FrameTicker.Now - _cueAt < 3 ? IslandController.CueColor(cue.Category) : Colors.White) : Colors.White;
        dc.DrawRoundedRectangle(B(fill), null, new Rect(bx, my - 2.5, Math.Max(5, bw * frac), 5), 2.5, 2.5);
        _rPrev = _rPlay = _rNext = _rLogo = _rShuffle = _rRepeat = _rSeek = _rHold = Rect.Empty;
    }

    private void DrawButtonBack(DrawingContext dc, Rect r, string id)
    {
        if (!IsMouseOver) return;
        var pos = Mouse.GetPosition(this);
        if (!r.Contains(pos)) return;
        byte a = _pressed == id ? (byte)0x30 : (byte)0x1A;
        dc.DrawEllipse(B(Color.FromArgb(a, 0xFF, 0xFF, 0xFF)), null, Center(r), r.Width / 2, r.Height / 2);
    }

    private void DrawArt(DrawingContext dc, Rect rect, double radius)
    {
        var art = _controller?.NowPlaying.Artwork;
        if (art is null)
        {
            dc.DrawRoundedRectangle(B(Raised), null, rect, radius * rect.Width / 58 + 3, radius * rect.Width / 58 + 3);
            IconGeometry.Draw(dc, Lucide.Music, Center(rect), rect.Width * 0.5, B(Gray), 2);
            return;
        }
        DrawImageTile(dc, art, rect, rect.Width < 30 ? 7 : radius, cover: true);
    }

    private static void DrawImageTile(DrawingContext dc, ImageSource image, Rect rect, double radius, bool cover = false)
    {
        dc.PushClip(new RectangleGeometry(rect, radius, radius));
        var target = rect;
        if (cover && image.Width > 0 && image.Height > 0 && Math.Abs(image.Width - image.Height) > 1)
        {
            // Fill the square: crop wide video thumbnails instead of letterboxing them.
            double scale = Math.Max(rect.Width / image.Width, rect.Height / image.Height);
            double w = image.Width * scale, h = image.Height * scale;
            target = new Rect(rect.Left + (rect.Width - w) / 2, rect.Top + (rect.Height - h) / 2, w, h);
        }
        dc.DrawImage(image, target);
        dc.Pop();
    }

    private ImageSource? GameIcon()
    {
        if (_controller is null) return null;
        var game = _controller.Engine.CurrentGame;
        // Outside games, the subject is the app in front (or the call app).
        IReadOnlyList<string> names;
        string id;
        if (game is not null) { id = game.Id; names = game.Executables; }
        else if (_controller.Engine.Status.ProcessName is { Length: > 0 } process) { id = "app:" + process; names = new[] { process }; }
        else return null;

        if (_gameIconId != id)
        {
            _gameIconId = id;
            _gameIcon = AppIconService.Request(names, icon =>
                        {
                            if (_gameIconId != id) return;
                            _gameIcon = icon;
                            InvalidateVisual();
                        })
                        ?? BrandIcons.Tile(game is not null ? names.Prepend(game.Id) : names);
        }
        return _gameIcon;
    }

    private static ImageSource Logo => _logo ??= LoadLogo();

    private static ImageSource LoadLogo()
    {
        var image = new BitmapImage(new Uri("pack://application:,,,/Earshot;component/Assets/logo.png"));
        image.Freeze();
        return image;
    }

    // ---------------------------------------------------------------- input

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverSince = FrameTicker.Now;
        Wake();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _leftAt = FrameTicker.Now;
        if (_dragging || IsMouseCaptured) return;
        _pressed = null;
        _press.Target = 0;
        Wake();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressed == "pill" && e.LeftButton == MouseButtonState.Pressed)
        {
            var screen = ScreenPoint(e.GetPosition(this));
            if (!_dragging && (screen - _downScreen).Length >= DragThreshold)
            {
                // Picked up: it lifts off its dock, shrinks to its compact pill and follows the pointer.
                _dragging = true;
                _press.Target = 0;
                DragStarted?.Invoke(this, _downScreen);
                Wake();
            }
            if (_dragging) DragMoved?.Invoke(this, screen);
            return;
        }
        if (_view == View.Player) InvalidateVisual(); // button hover rings
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pos = e.GetPosition(this);
        // Buttons are only ever buttons; anywhere else on the island can be picked up (or clicked).
        _pressed = HitButton(pos) ?? (_pill.Contains(pos) ? "pill" : null);
        if (_pressed == "pill") _press.Target = 1;
        _downScreen = ScreenPoint(pos);
        CaptureMouse();
        e.Handled = true;
        Wake();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragging) EndDrag(ScreenPoint(Mouse.GetPosition(this)));
    }

    private void EndDrag(Point screen)
    {
        _dragging = false;
        _pressed = null;
        _press.Target = 0;
        _hoverSince = FrameTicker.Now + 0.6; // just set down: don't burst open under the pointer
        DragEnded?.Invoke(this, screen);
        Wake();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pos = e.GetPosition(this);
        if (_dragging)
        {
            var screen = ScreenPoint(pos);
            _dragging = false; // so losing capture below doesn't end the drag a second time
            ReleaseMouseCapture();
            EndDrag(screen);
            e.Handled = true;
            return;
        }
        ReleaseMouseCapture();
        string? was = _pressed;
        _pressed = null;
        _press.Target = 0;
        Wake();
        e.Handled = true;
        if (was is null) return;
        string? now = HitButton(pos) ?? (_pill.Contains(pos) ? "pill" : null);
        if (now != was) return;

        var np = _controller?.NowPlaying;
        switch (was)
        {
            case "prev": _ = np?.PreviousAsync(); break;
            case "play": _ = np?.TogglePlayPauseAsync(); break;
            case "next": _ = np?.NextAsync(); break;
            case "shuffle": _ = np?.ToggleShuffleAsync(); break;
            case "repeat": _ = np?.CycleRepeatAsync(); break;
            case "seek":
                if (np is not null && _rSeek.Width > 8) _ = np.SeekAsync((pos.X - (_rSeek.Left + 4)) / (_rSeek.Width - 8));
                break;
            case "hold": HoldRequested?.Invoke(this, EventArgs.Empty); break;
            default: OpenRequested?.Invoke(this, ScreenRect(_pill)); break;
        }
    }

    private string? HitButton(Point p)
    {
        if (_view != View.Player) return null;
        if (_rPrev.Contains(p)) return "prev";
        if (_rPlay.Contains(p)) return "play";
        if (_rNext.Contains(p)) return "next";
        if (_rShuffle.Contains(p)) return "shuffle";
        if (_rRepeat.Contains(p)) return "repeat";
        if (_rSeek.Contains(p)) return "seek";
        if (_rHold.Contains(p)) return "hold";
        if (_rLogo.Contains(p)) return "logo";
        return null;
    }

    /// <summary>A point in this control as screen DIPs (the units window Left/Top use).</summary>
    private Point ScreenPoint(Point local)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return local;
        return source.CompositionTarget.TransformFromDevice.Transform(PointToScreen(local));
    }

    private Rect ScreenRect(Rect local)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return local;
        var a = source.CompositionTarget.TransformFromDevice.Transform(PointToScreen(local.TopLeft));
        var b = source.CompositionTarget.TransformFromDevice.Transform(PointToScreen(local.BottomRight));
        return new Rect(a, b);
    }

    // ---------------------------------------------------------------- helpers

    private static Point Center(Rect r) => new(r.Left + r.Width / 2, r.Top + r.Height / 2);

    private static string Time(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private SolidColorBrush B(Color c)
    {
        uint key = (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B);
        if (_brushes.TryGetValue(key, out var b)) return b;
        if (_brushes.Count > 200) _brushes.Clear();
        b = new SolidColorBrush(c);
        b.Freeze();
        _brushes[key] = b;
        return b;
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
