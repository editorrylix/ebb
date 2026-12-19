using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Earshot.App.Motion;
using Earshot.App.Services;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;

namespace Earshot.App.Island;

/// <summary>
/// The dynamic island. One element draws everything (shape, text, artwork, live water) so a frame
/// is a single cheap render pass. Shape and content move on springs: size changes keep their
/// velocity when interrupted, old content dissolves while new content settles in, and cues land
/// as ripples in water whose level is the music's volume.
/// </summary>
/// <remarks>
/// <see cref="Hosted"/> = false is the floating overlay (compact pill that grows into a
/// notification). Hosted = true is the dashboard version that expands into a full live panel.
/// </remarks>
public sealed class IslandView : FrameworkElement, IFrameAnimated
{
    private static readonly Color Fill = Color.FromRgb(0x0B, 0x0B, 0x0C);
    private static readonly Color White = Colors.White;
    private static readonly Color Gray = Color.FromRgb(0x98, 0x98, 0x9F);
    private static readonly Color Dim = Color.FromRgb(0x63, 0x63, 0x69);

    private readonly Spring _width = Springs.Morph(160);
    private readonly Spring _height = Springs.Morph(36);
    private readonly Spring _radius = Springs.Morph(18);
    private readonly Spring _presence = Springs.Morph(0);
    private readonly Spring _mix = Springs.Content(1);
    private readonly Spring _level = Springs.Liquid(1);
    private readonly Spring _bump = Springs.Bouncy(0);
    private readonly WaterSurface _water = new();
    private readonly WaterSurface _miniWater = new();
    private readonly TextCache _text = new();
    private readonly double[] _bars = new double[5];
    private readonly Random _random = new();

    private IslandController? _controller;
    private IslandKind _from = IslandKind.Hidden;
    private IslandKind _to = IslandKind.Hidden;
    private bool _userCollapsed;
    private bool _framesRequested;
    private (CueCategory Category, double Time, double Importance)? _lastCue;
    private SessionStats? _session;
    private double _sessionPolledAt = double.NegativeInfinity;
    private Window? _window;
    private Brush? _waterFront, _waterBack, _miniFront, _miniBack;
    private Pen? _waterHighlight, _borderPen;
    private Brush _volumeBrush = Brushes.White;
    private Pen? _accentRing, _clutchRing;
    private readonly Pen _capPen = MakeCapPen();

    private static Pen MakeCapPen()
    {
        var p = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), 1);
        p.Freeze();
        return p;
    }

    public IslandView()
    {
        SnapsToDevicePixels = false;
        // Text here is redrawn every frame under opacity and transforms: grayscale with animated
        // hinting avoids ClearType's stray coloured pixels and glyphs that shimmer as they move.
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Animated);
        Loaded += (_, _) => { _text.PixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip; Wake(); };
        Unloaded += (_, _) => FrameTicker.Cancel(this);
        IsVisibleChanged += (_, _) => { if (IsVisible) Wake(); };
        SizeChanged += (_, _) => Wake();
        BuildPaints();
    }

    private const double ExpandedHeight = 300;
    private double _measuredHeight;

    /// <summary>Dashboard mode: bigger, expands into a live panel, click to collapse.</summary>
    public bool Hosted { get; set; }

    /// <summary>Overlay only: grow upward from the bottom edge instead of down from the top.</summary>
    public bool AnchorBottom { get; set; }

    /// <summary>Overlay only: "always", "activity" or "off".</summary>
    public string OverlayMode { get; set; } = "always";

    public IslandController? Controller
    {
        get => _controller;
        set
        {
            if (_controller is not null)
            {
                _controller.Changed -= OnControllerChanged;
                _controller.Cue -= OnCue;
                _controller.KindMayHaveChanged -= OnControllerChanged;
            }
            _controller = value;
            if (_controller is not null)
            {
                _controller.Changed += OnControllerChanged;
                _controller.Cue += OnCue;
                _controller.KindMayHaveChanged += OnControllerChanged;
            }
            Wake();
        }
    }

    /// <summary>True while the island is showing something (overlay window uses this to hide itself).</summary>
    public bool IsShowing => _presence.Value > 0.01 || _presence.Target > 0;

    private void OnControllerChanged(object? sender, EventArgs e) => Wake();

    private void OnCue(object? sender, CueEvent cue)
    {
        bool mattered = cue.Importance >= 0.02;
        double x = cue.Category switch
        {
            CueCategory.Footstep => 0.22,
            CueCategory.Voice => 0.5,
            CueCategory.Utility => 0.72,
            _ => 0.86,
        } + (_random.NextDouble() - 0.5) * 0.12;
        if (Hosted) x = 0.95 + (_random.NextDouble() - 0.5) * 0.04;
        var tint = IslandController.CueColor(cue.Category);
        double strength = mattered ? 0.35 + 0.65 * cue.Importance : 0.12;
        _water.Ripple(x, strength, tint);
        _miniWater.Ripple(x, strength, tint);
        if (mattered)
        {
            _bump.Kick(1.6 * cue.Importance + 0.4);
            _lastCue = (cue.Category, FrameTicker.Now, cue.Importance);
        }
        Wake();
    }

    private void Wake()
    {
        if (_framesRequested || !IsLoaded) return;
        _framesRequested = true;
        FrameTicker.Request(this);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!Hosted) return;
        _userCollapsed = !_userCollapsed;
        _bump.Kick(1.2);
        Wake();
    }

    // ================================================================== animation

    bool IFrameAnimated.OnFrame(double dt)
    {
        if (_controller is null || !IsVisible)
        {
            _framesRequested = false;
            return false;
        }

        bool reduce = ThemeService.ReduceMotion;
        var engine = _controller.Engine;
        var kind = DesiredKind();
        if (kind != _to)
        {
            _from = _to;
            _to = kind;
            _mix.Snap(0);
            _mix.Target = 1;
        }

        var (w, h, r, presence) = TargetShape(kind);
        _width.Target = w;
        _height.Target = h;
        _radius.Target = r;
        _presence.Target = presence;

        double duck = engine.CurrentDuckDb;
        double gain = Math.Pow(10, -duck / 20);
        _level.Target = gain;

        double gameLevel = Math.Clamp((engine.GameLevelDb + 62) / 56, 0, 1);
        bool live = kind is IslandKind.Listening or IslandKind.Ducking or IslandKind.Clutch;
        _water.AmbientTarget = live ? gameLevel : 0;
        _miniWater.AmbientTarget = live ? gameLevel : 0;

        bool moving = false;
        if (reduce)
        {
            _width.Snap(w); _height.Snap(h); _radius.Snap(r); _presence.Snap(presence); _mix.Snap(1); _level.Snap(gain); _bump.Snap(0);
        }
        else
        {
            moving |= _width.Step(dt);
            moving |= _height.Step(dt);
            moving |= _radius.Step(dt);
            moving |= _presence.Step(dt);
            moving |= _mix.Step(dt);
            moving |= _level.Step(dt);
            moving |= _bump.Step(dt);
        }

        // The dashboard island takes real layout space, so content below glides down as it grows.
        if (Hosted && Math.Abs(_height.Value - _measuredHeight) > 0.5) InvalidateMeasure();

        bool waterVisible = Hosted ? !_userCollapsed && live : kind == IslandKind.Ducking;
        if (waterVisible || !_water.IsCalm)
        {
            _water.Step(dt);
            _miniWater.Step(dt);
        }

        for (int i = 0; i < _bars.Length; i++)
        {
            double shape = i switch { 0 or 4 => 0.55, 1 or 3 => 0.8, _ => 1.0 };
            double target = live ? Math.Max(0.16, gameLevel * shape * (0.65 + _random.NextDouble() * 0.35)) : 0.16;
            _bars[i] += (target - _bars[i]) * (target > _bars[i] ? 0.55 : 0.16);
        }

        if (Hosted && engine.Now - _sessionPolledAt > 0.5)
        {
            _sessionPolledAt = engine.Now;
            _session = engine.CurrentSession ?? engine.LastSession;
        }

        // An announcement keeps us awake until it expires; live states keep the water moving.
        bool announcing = _controller.Announcement is { } a && a.Until > FrameTicker.Now;
        bool ambient = (live && _presence.Value > 0.01 && !reduce) || announcing || !_water.IsCalm;

        // Moving springs get every frame. Ambient motion alone (water at rest, a pulsing dot) runs on
        // single scheduled frames instead, so the render loop idles in between: 30 fps in front,
        // 12 fps for the dashboard when another window (usually the game) has focus.
        InvalidateVisual();
        if (moving) return true;
        _framesRequested = false;
        if (ambient)
        {
            bool background = Hosted && (_window ??= Window.GetWindow(this)) is { IsActive: false };
            FrameTicker.RequestAfter(this, background ? 1.0 / 12 : 1.0 / 30);
        }
        return false;
    }
    private IslandKind DesiredKind()
    {
        var c = _controller!;
        var kind = c.Kind(Hosted);
        if (Hosted) return kind;
        if (OverlayMode == "off") return IslandKind.Hidden;
        return kind switch
        {
            IslandKind.Waiting or IslandKind.Paused => IslandKind.Hidden,
            IslandKind.Listening when OverlayMode == "activity" => IslandKind.Hidden,
            _ => kind,
        };
    }

    private (double W, double H, double R, double Presence) TargetShape(IslandKind kind)
    {
        var c = _controller!;
        if (Hosted)
        {
            double avail = Math.Max(200, ActualWidth);
            double compactW = Math.Min(avail, 540);
            bool expanded = !_userCollapsed && kind is IslandKind.Listening or IslandKind.Ducking or IslandKind.Clutch;
            if (_userCollapsed && kind is IslandKind.Listening or IslandKind.Ducking or IslandKind.Clutch) expanded = false;
            return expanded
                ? (avail, ExpandedHeight, 30, 1)
                : (compactW, 76, 38, 1);
        }

        switch (kind)
        {
            case IslandKind.Listening:
            {
                double nameW = _text.Get(Trim(c.GameName, 26), 12.5, TextCache.TextSemi, White).WidthIncludingTrailingWhitespace;
                return (Math.Clamp(34 + nameW + 18 + 24 + 16, 170, 320), 38, 19, 1);
            }
            case IslandKind.Ducking:
                return (372, 66, 30, 1);
            case IslandKind.Clutch:
                return (262, 40, 20, 1);
            case IslandKind.Announce when c.Announcement is { } a:
            {
                double tw = _text.Get(a.Title, 14, TextCache.TextSemi, White).WidthIncludingTrailingWhitespace;
                double sw = _text.Get(a.Subtitle, 12, TextCache.Text, Gray).WidthIncludingTrailingWhitespace;
                return (Math.Clamp(16 + 40 + 14 + Math.Max(tw, sw) + 26, 280, 460), 66, 30, 1);
            }
            default:
                return (Math.Max(120, _width.Value * 0.6), 30, 15, 0);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!Hosted) return base.MeasureOverride(availableSize);
        _measuredHeight = _height.Value;
        double w = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(w, Math.Max(76, _height.Value) + 16);
    }

    // ================================================================== drawing

    protected override void OnRender(DrawingContext dc)
    {
        if (_controller is null) return;
        double presence = Math.Clamp(_presence.Value, 0, 1.2);
        if (presence < 0.01) return;

        double bump = Hosted ? _bump.Value * 4 : _bump.Value * 10;
        double w = Math.Max(20, _width.Value * Lerp(0.55, 1, Math.Min(1, presence)) + bump);
        double h = Math.Max(10, _height.Value * Lerp(0.5, 1, Math.Min(1, presence)) + bump * 0.25);
        double r = Math.Min(_radius.Value, h / 2);
        double x = (ActualWidth - w) / 2;
        double y = Hosted ? 1 : AnchorBottom ? ActualHeight - h - 10 : 10;
        var shape = new Rect(x, y, w, h);
        double alpha = Math.Clamp(presence, 0, 1);

        dc.PushOpacity(alpha);
        DrawShadow(dc, shape, r);
        dc.DrawRoundedRectangle(B(Fill), _borderPen, shape, r, r);

        var clip = new RectangleGeometry(shape, r, r);
        clip.Freeze();
        dc.PushClip(clip);

        double mix = Math.Clamp(_mix.Value, 0, 1);
        if (mix < 1 && _from != IslandKind.Hidden)
        {
            double outAlpha = 1 - SmoothStep(Math.Min(1, mix * 1.8));
            if (outAlpha > 0.01) DrawContent(dc, _from, shape, outAlpha, 0);
        }
        double inAlpha = SmoothStep(Math.Clamp((mix - 0.22) / 0.78, 0, 1));
        DrawContent(dc, _to, shape, inAlpha, (1 - EaseOut(mix)) * 8);

        dc.Pop();
        if (!Hosted && _to is IslandKind.Ducking or IslandKind.Clutch)
        {
            dc.PushOpacity(inAlpha);
            dc.DrawRoundedRectangle(null, _to == IslandKind.Clutch ? _clutchRing : _accentRing, shape, r, r);
            dc.Pop();
        }
        dc.Pop();
    }

    private void DrawContent(DrawingContext dc, IslandKind kind, Rect s, double alpha, double rise)
    {
        if (alpha < 0.01) return;
        dc.PushOpacity(alpha);
        dc.PushTransform(new TranslateTransform(0, rise));
        if (Hosted) DrawHosted(dc, kind, s);
        else DrawOverlay(dc, kind, s);
        dc.Pop();
        dc.Pop();
    }

    private void DrawOverlay(DrawingContext dc, IslandKind kind, Rect s)
    {
        var c = _controller!;
        double cy = s.Top + s.Height / 2;
        switch (kind)
        {
            case IslandKind.Listening:
            {
                DrawDot(dc, new Point(s.Left + 20, cy), IslandController.Green, pulse: true);
                var name = _text.Get(Trim(c.GameName, 26), 12.5, TextCache.TextSemi, White, _width.Target - 90);
                dc.DrawText(name, new Point(s.Left + 34, cy - name.Height / 2));
                DrawBars(dc, new Rect(s.Right - 38, cy - 7, 22, 14), Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
                break;
            }
            case IslandKind.Ducking:
            {
                var art = new Rect(s.Left + 13, cy - 20, 40, 40);
                DrawArtwork(dc, art, 11);
                double duck = c.Engine.CurrentDuckDb;
                var title = _text.Get($"Music \u2212{duck:0} dB", 15, TextCache.Display, White);
                dc.DrawText(title, new Point(art.Right + 12, cy - 19));
                string sub = CueLine() ?? TrackLine() ?? $"{c.GameName} · {c.PresetName}";
                var subText = _text.Get(sub, 12, TextCache.Text, Gray, _width.Target - 74 - 100);
                dc.DrawText(subText, new Point(art.Right + 12, cy + 2));
                var pool = new Rect(s.Right - 92, cy - 21, 78, 42);
                var poolClip = new RectangleGeometry(pool, 12, 12);
                dc.DrawRoundedRectangle(B(Color.FromRgb(0x1C, 0x1C, 0x1F)), null, pool, 12, 12);
                dc.PushClip(poolClip);
                _miniWater.Draw(dc, pool, 0.12 + 0.72 * _level.Value, 2.2, _miniFront!, _miniBack!, _waterHighlight!);
                dc.Pop();
                break;
            }
            case IslandKind.Clutch:
            {
                var glyph = _text.Get("\uE72E", 13, TextCache.Icons, IslandController.Red);
                dc.DrawText(glyph, new Point(s.Left + 16, cy - glyph.Height / 2));
                var t = _text.Get("Clutch", 12.5, TextCache.TextSemi, White);
                dc.DrawText(t, new Point(s.Left + 38, cy - t.Height / 2));
                var sub = _text.Get($"music \u2212{c.Engine.CurrentDuckDb:0} dB", 12, TextCache.Text, Gray);
                dc.DrawText(sub, new Point(s.Left + 44 + t.Width, cy - sub.Height / 2));
                DrawDot(dc, new Point(s.Right - 20, cy), IslandController.Red, pulse: true);
                break;
            }
            case IslandKind.Announce when c.Announcement is { } a:
            {
                var tile = new Rect(s.Left + 13, cy - 20, 40, 40);
                dc.DrawRoundedRectangle(B(Color.FromArgb(0x33, a.Tint.R, a.Tint.G, a.Tint.B)), null, tile, 12, 12);
                var glyph = _text.Get(a.Glyph, 16, TextCache.Icons, a.Tint);
                dc.DrawText(glyph, new Point(tile.Left + (tile.Width - glyph.Width) / 2, tile.Top + (tile.Height - glyph.Height) / 2));
                var title = _text.Get(a.Title, 14, TextCache.TextSemi, White, _width.Target - 90);
                dc.DrawText(title, new Point(tile.Right + 13, cy - 19));
                var sub = _text.Get(a.Subtitle, 12, TextCache.Text, Gray, _width.Target - 90);
                dc.DrawText(sub, new Point(tile.Right + 13, cy + 1));
                break;
            }
        }
    }

    private void DrawHosted(DrawingContext dc, IslandKind kind, Rect s)
    {
        var c = _controller!;
        bool live = kind is IslandKind.Listening or IslandKind.Ducking or IslandKind.Clutch;
        bool expanded = live && !_userCollapsed && s.Height > 140;

        if (!expanded)
        {
            double cy = s.Top + s.Height / 2;
            (Color dot, string title, string sub) = kind switch
            {
                IslandKind.Paused => (IslandController.Amber, "Earshot is paused", "Your music plays untouched"),
                IslandKind.Clutch => (IslandController.Red, "Clutch mode", $"Music held down · {c.ClutchHotkey} to release"),
                IslandKind.Listening or IslandKind.Ducking => (IslandController.Green, c.GameName, $"{c.PresetName} · music {VolumeText()} · click to expand"),
                _ => (Color.FromRgb(0x8E, 0x8E, 0x93), "Waiting for a game", $"{c.GameCount} games ready \u00B7 starts listening on its own"),
            };
            // Soft light in the state's colour behind the mark, then the app mark with a status badge.
            var tint = kind == IslandKind.Waiting ? IslandController.Violet : dot;
            dc.DrawRectangle(Glow(tint), null, new Rect(s.Left - 110, s.Top - 130, 380, 320));
            var mark = new Rect(s.Left + 20, cy - 19, 38, 38);
            dc.DrawImage(Logo, mark);
            var badge = new Point(mark.Right - 3, mark.Bottom - 3);
            dc.DrawEllipse(B(Fill), null, badge, 7, 7);
            DrawDot(dc, badge, dot, pulse: live, size: 4.2);

            double textLeft = mark.Right + 14;
            double rightReserve = live ? 70 : 150;
            var t = _text.Get(title, 15, TextCache.TextSemi, White, s.Width - (textLeft - s.Left) - rightReserve);
            dc.DrawText(t, new Point(textLeft, cy - 20));
            var st = _text.Get(sub, 12.5, TextCache.Text, Gray, s.Width - (textLeft - s.Left) - rightReserve);
            dc.DrawText(st, new Point(textLeft, cy + 1));
            if (live) DrawBars(dc, new Rect(s.Right - 50, cy - 8, 24, 16), Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF));
            else DrawKeycaps(dc, kind == IslandKind.Paused ? c.Hotkey : c.ClutchHotkey, kind == IslandKind.Paused ? "resume" : "clutch", s.Right - 24, cy);
            return;
        }

        // Soft state-coloured light in the top-left corner and a glass edge along the top.
        (Color chip, string chipText) = kind switch
        {
            IslandKind.Clutch => (IslandController.Red, "CLUTCH"),
            IslandKind.Ducking => (IslandController.Violet, "LOWERING MUSIC"),
            _ => (IslandController.Green, "LISTENING"),
        };
        dc.DrawRectangle(Glow(chip), null, new Rect(s.Left - 120, s.Top - 140, 520, 340));

        // ---- The water graph: the surface is the music volume over the last 24 seconds,
        // oldest on the left, "now" on the right edge where new cues splash in.
        var graph = new Rect(s.Left, s.Top + GraphTop, s.Width, s.Height - GraphTop);
        BuildProfile(c.Engine);
        dc.PushOpacityMask(_graphFade!);
        _water.Draw(dc, graph, 0.5, 4.2, _waterFront!, _waterBack!, _waterHighlight!);
        dc.DrawRectangle(_waterDepth, null, graph);
        DrawCueMarkers(dc, c.Engine, graph);
        dc.Pop();
        var ago = _text.Get($"{(int)HistorySeconds}s ago", 10.5, TextCache.Text, Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
        dc.DrawText(ago, new Point(graph.Left + 26, graph.Bottom - ago.Height - 12));
        var now = _text.Get("now", 10.5, TextCache.TextSemi, Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        dc.DrawText(now, new Point(graph.Right - now.Width - 26, graph.Bottom - now.Height - 12));

        // ---- Header: state chip, game, preset and time on the left; volume on the right.
        double left = s.Left + 28, top = s.Top + 22, right = s.Right - 28;
        var chipFt = _text.Get(chipText, 10.5, TextCache.TextSemi, chip);
        var chipRect = new Rect(left, top, chipFt.Width + 34, 24);
        dc.DrawRoundedRectangle(B(Color.FromArgb(0x24, chip.R, chip.G, chip.B)), null, chipRect, 12, 12);
        DrawDot(dc, new Point(chipRect.Left + 13, chipRect.Top + 12), chip, pulse: true, size: 3.2);
        dc.DrawText(chipFt, new Point(chipRect.Left + 24, chipRect.Top + (24 - chipFt.Height) / 2));

        var game = _text.Get(c.GameName, 26, TextCache.Display, White, s.Width * 0.55);
        dc.DrawText(game, new Point(left - 1, top + 32));
        string elapsed = _session is { } ss && c.State == EngineState.Listening ? $" \u00B7 {FormatDuration(ss.Duration)}" : "";
        var preset = _text.Get($"{c.PresetName} preset{elapsed}", 13, TextCache.Text, Gray, s.Width * 0.55);
        dc.DrawText(preset, new Point(left, top + 68));

        double gain = _level.Value;
        var vol = VolumeFigure($"{Math.Round(gain * 100):0}%");
        dc.DrawText(vol, new Point(right - vol.Width, top - 6));
        double duck = c.Engine.CurrentDuckDb;
        var volSub = _text.Get(duck >= 0.5 ? $"music \u2212{duck:0.0} dB" : "music at your volume", 12, TextCache.TextSemi,
            duck >= 0.5 ? Color.FromRgb(0xC9, 0xB8, 0xFF) : Gray);
        dc.DrawText(volSub, new Point(right - volSub.Width, top + 60));

        // ---- Second row: what's playing (or what was just heard), and this session's counts.
        double rowY = top + 98;
        if (c.ShowNowPlaying && c.NowPlaying.HasTrack)
        {
            var art = new Rect(left, rowY, 36, 36);
            DrawArtwork(dc, art, 9);
            var tt = _text.Get(c.NowPlaying.Title ?? "", 13, TextCache.TextSemi, White, s.Width * 0.38);
            dc.DrawText(tt, new Point(art.Right + 11, rowY + 1));
            var ta = _text.Get(c.NowPlaying.Artist ?? "", 12, TextCache.Text, Gray, s.Width * 0.38);
            dc.DrawText(ta, new Point(art.Right + 11, rowY + 19));
        }
        else if (CueLine() is { } cueLine)
        {
            var cl = _text.Get(cueLine, 13, TextCache.TextSemi, White);
            dc.DrawText(cl, new Point(left, rowY + 9));
        }
        else
        {
            var hint = _text.Get("Sounds that matter will show up on the water below", 12.5, TextCache.Text, Dim, s.Width * 0.5);
            dc.DrawText(hint, new Point(left, rowY + 9));
        }

        if (_session is { } st2)
        {
            var items = new (CueCategory Cat, int Count, string Label)[]
            {
                (CueCategory.Footstep, st2.Footsteps, "steps"),
                (CueCategory.Voice, st2.Voices, "voice"),
                (CueCategory.Utility, st2.Utility, "utility"),
                (CueCategory.Impact, st2.Impacts, "gunfire"),
            };
            double cx = right;
            for (int i = items.Length - 1; i >= 0; i--)
            {
                var (cat, count, label) = items[i];
                var lab = _text.Get(label, 11.5, TextCache.Text, Gray);
                var num = _text.Get(count.ToString(), 13, TextCache.TextSemi, White);
                double itemW = 24 + num.Width + 5 + lab.Width;
                cx -= itemW;
                var col = IslandController.CueColor(cat);
                var pill = new Rect(cx, rowY + 6, itemW, 26);
                dc.DrawRoundedRectangle(B(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), null, pill, 13, 13);
                dc.DrawEllipse(B(col), null, new Point(cx + 12, rowY + 19), 3.5, 3.5);
                dc.DrawText(num, new Point(cx + 20, rowY + 19 - num.Height / 2));
                dc.DrawText(lab, new Point(cx + 20 + num.Width + 5, rowY + 19 - lab.Height / 2));
                cx -= 8;
            }
        }
    }

    // ================================================================== water graph

    private const double HistorySeconds = 24;
    private const double GraphTop = 150;
    private readonly double[] _profile = new double[72];
    private readonly List<TimelinePoint> _timeline = new(600);
    private readonly List<CueEvent> _cueHistory = new(64);
    private readonly Dictionary<Color, Brush> _glows = new();
    private Brush? _graphFade, _waterDepth;
    private FormattedText? _volFigure;
    private string? _volFigureText;

    /// <summary>Volume level (0..1) to water height inside the graph.</summary>
    private static double WaterLevel(double gain) => 0.16 + 0.62 * Math.Clamp(gain, 0, 1);

    private void BuildProfile(AdaptiveAudioEngine engine)
    {
        double now = engine.Now, start = now - HistorySeconds;
        engine.CopyTimeline(start, _timeline);
        int n = _profile.Length;
        int j = 0;
        double last = _level.Value;
        for (int i = 0; i < n; i++)
        {
            // Average the samples that fall in this column so the surface has no steps.
            double t0 = start + HistorySeconds * i / n, t1 = start + HistorySeconds * (i + 1) / n;
            double sum = 0; int count = 0;
            while (j < _timeline.Count && _timeline[j].Time < t0) j++;
            int k = j;
            while (k < _timeline.Count && _timeline[k].Time < t1)
            {
                sum += Math.Pow(10, -_timeline[k].DuckDb / 20);
                count++; k++;
            }
            double gain = count > 0 ? sum / count : (i == 0 ? 1 : double.NaN);
            _profile[i] = double.IsNaN(gain) ? _profile[Math.Max(0, i - 1)] : WaterLevel(gain);
        }
        // The right edge follows the live spring, so "now" moves the moment the music does.
        _profile[n - 1] = WaterLevel(last);
        _profile[n - 2] = (_profile[n - 2] + _profile[n - 1]) / 2;
        _water.SetProfile(_profile);
    }

    private void DrawCueMarkers(DrawingContext dc, AdaptiveAudioEngine engine, Rect graph)
    {
        double now = engine.Now, start = now - HistorySeconds;
        engine.CopyCues(start, _cueHistory);
        foreach (var cue in _cueHistory)
        {
            if (cue.Importance < 0.02) continue;
            double u = (cue.Time - start) / HistorySeconds;
            if (u < 0.02 || u > 1) continue;
            double x = graph.Left + u * graph.Width;
            double y = _water.SurfaceAt(u, graph, 0.5, 4.2) - 9;
            var col = IslandController.CueColor(cue.Category);
            double age = now - cue.Time;
            double r = 3 + 1.8 * cue.Importance;
            if (age < 1.2)
            {
                double t = age / 1.2;
                dc.DrawEllipse(B(Color.FromArgb((byte)((1 - t) * 110), col.R, col.G, col.B)), null, new Point(x, y), r + t * 12, r + t * 12);
            }
            dc.DrawEllipse(B(Color.FromArgb(0x38, col.R, col.G, col.B)), null, new Point(x, y), r + 4, r + 4);
            dc.DrawEllipse(B(col), null, new Point(x, y), r, r);
        }
    }

    private FormattedText VolumeFigure(string text)
    {
        if (_volFigure is not null && _volFigureText == text) return _volFigure;
        _volFigure = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            52, _volumeBrush, _text.PixelsPerDip);
        _volFigureText = text;
        return _volFigure;
    }

    private Brush Glow(Color c)
    {
        if (_glows.TryGetValue(c, out var b)) return b;
        var g = new RadialGradientBrush(Color.FromArgb(0x42, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B))
        {
            Center = new Point(0.32, 0.4), GradientOrigin = new Point(0.32, 0.4), RadiusX = 0.5, RadiusY = 0.5,
        };
        g.Freeze();
        _glows[c] = g;
        return g;
    }
    private void DrawShadow(DrawingContext dc, Rect shape, double r)
    {
        // A few soft layers instead of a blur effect: costs almost nothing to redraw each frame.
        double strength = Hosted ? (ThemeService.IsDark ? 0.5 : 0.18) : 0.45;
        for (int i = 1; i <= 5; i++)
        {
            double grow = i * 2.4;
            var rect = new Rect(shape.Left - grow, shape.Top - grow + 3 + i, shape.Width + grow * 2, shape.Height + grow * 2);
            byte a = (byte)(255 * strength * 0.06 * (6 - i) / 5);
            dc.DrawRoundedRectangle(B(Color.FromArgb(a, 0, 0, 0)), null, rect, r + grow, r + grow);
        }
    }

    private void DrawDot(DrawingContext dc, Point at, Color color, bool pulse, double size = 4)
    {
        if (pulse && !ThemeService.ReduceMotion)
        {
            double t = (FrameTicker.Now % 1.8) / 1.8;
            byte ha = (byte)((1 - t) * 90);
            dc.DrawEllipse(B(Color.FromArgb(ha, color.R, color.G, color.B)), null, at, size + t * size * 1.75, size + t * size * 1.75);
        }
        dc.DrawEllipse(B(color), null, at, size, size);
    }

    private void DrawBars(DrawingContext dc, Rect area, Color color)
    {
        double ducked = Math.Clamp(1 - _level.Value, 0, 1);
        var violet = IslandController.Violet;
        var mixed = Color.FromArgb(color.A,
            (byte)(color.R + (violet.R - color.R) * Math.Min(1, ducked * 3)),
            (byte)(color.G + (violet.G - color.G) * Math.Min(1, ducked * 3)),
            (byte)(color.B + (violet.B - color.B) * Math.Min(1, ducked * 3)));
        var brush = B(mixed);
        double gap = 2.2, bw = (area.Width - gap * 4) / 5;
        for (int i = 0; i < 5; i++)
        {
            double bh = Math.Max(bw, _bars[i] * area.Height);
            dc.DrawRoundedRectangle(brush, null, new Rect(area.Left + i * (bw + gap), area.Top + (area.Height - bh) / 2, bw, bh), bw / 2, bw / 2);
        }
    }

    private void DrawArtwork(DrawingContext dc, Rect rect, double radius)
    {
        var art = _controller!.ShowNowPlaying ? _controller.NowPlaying.Artwork : null;
        if (art is not null)
        {
            var clip = new RectangleGeometry(rect, radius, radius);
            dc.PushClip(clip);
            dc.DrawImage(art, rect);
            dc.Pop();
            return;
        }
        var violet = IslandController.Violet;
        var bg = new LinearGradientBrush(Color.FromRgb(0x6E, 0x56, 0xCF), Color.FromRgb(0x3E, 0x2C, 0x8F), 45);
        bg.Freeze();
        dc.DrawRoundedRectangle(bg, null, rect, radius, radius);
        var glyph = _text.Get("\uE8D6", 15, TextCache.Icons, Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF));
        dc.DrawText(glyph, new Point(rect.Left + (rect.Width - glyph.Width) / 2, rect.Top + (rect.Height - glyph.Height) / 2));
        _ = violet;
    }

    /// <summary>The Earshot mark: a dot and three arcs.</summary>
    private void DrawEar(DrawingContext dc, Point center)
    {
        var pen = new Pen(B(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)), 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawEllipse(pen.Brush, null, new Point(center.X - 8, center.Y), 2, 2);
        for (int i = 1; i <= 3; i++)
        {
            double rr = 3 + i * 3.6;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                double a = 0.85;
                ctx.BeginFigure(new Point(center.X - 8 + rr * Math.Cos(-a), center.Y + rr * Math.Sin(-a)), false, false);
                ctx.ArcTo(new Point(center.X - 8 + rr * Math.Cos(a), center.Y + rr * Math.Sin(a)), new Size(rr, rr), 0, false, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(null, pen, g);
        }
    }

    private static ImageSource? _logo;

    /// <summary>The app mark, decoded once and shared.</summary>
    private static ImageSource Logo
    {
        get
        {
            if (_logo is not null) return _logo;
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri("pack://application:,,,/Earshot;component/Assets/logo.png");
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return _logo = image;
        }
    }

    /// <summary>A hotkey drawn as small keycaps, right-aligned at <paramref name="right"/>.</summary>
    private void DrawKeycaps(DrawingContext dc, string gesture, string label, double right, double cy)
    {
        var keys = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double x = right;
        var capFill = B(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        for (int i = keys.Length - 1; i >= 0; i--)
        {
            var k = _text.Get(keys[i], 11, TextCache.TextSemi, Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF));
            double w = Math.Max(22, k.Width + 12);
            x -= w;
            var cap = new Rect(x, cy - 11, w, 22);
            dc.DrawRoundedRectangle(capFill, _capPen, cap, 6, 6);
            dc.DrawText(k, new Point(cap.Left + (w - k.Width) / 2, cy - k.Height / 2));
            x -= 4;
        }
        var l = _text.Get(label, 11.5, TextCache.Text, Dim);
        dc.DrawText(l, new Point(x - 4 - l.Width, cy - l.Height / 2));
    }

    private string? CueLine()
    {
        if (_lastCue is not { } cue || FrameTicker.Now - cue.Time > 1.6) return null;
        return $"{IslandController.CueLabel(cue.Category)} \u00B7 lowering music";
    }

    private string? TrackLine()
    {
        var np = _controller!.NowPlaying;
        if (!_controller.ShowNowPlaying || !np.HasTrack) return null;
        return string.IsNullOrWhiteSpace(np.Artist) ? np.Title : $"{np.Title} \u00B7 {np.Artist}";
    }

    private string VolumeText() => $"{Math.Round(_level.Value * 100):0}%";

    private static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}:{t.Seconds:00}";

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "\u2026";

    private void BuildPaints()
    {
        // Water: violet into magenta into pink across, fading into the island below.
        _waterFront = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0xC8, 0x6D, 0x4D, 0xFF), 0),
            new(Color.FromArgb(0xC8, 0xA9, 0x4D, 0xFF), 0.55),
            new(Color.FromArgb(0xC8, 0xFF, 0x4F, 0xA3), 1),
        }, new Point(0, 0), new Point(1, 0)));
        _waterBack = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x50, 0x4F, 0x8B, 0xFF), 0),
            new(Color.FromArgb(0x50, 0x8F, 0x5C, 0xFF), 1),
        }, new Point(0, 0), new Point(1, 0)));
        _waterDepth = Freeze(new LinearGradientBrush(Color.FromArgb(0x00, Fill.R, Fill.G, Fill.B), Color.FromArgb(0xE6, Fill.R, Fill.G, Fill.B), 90));
        _graphFade = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x00, 0, 0, 0), 0),
            new(Color.FromArgb(0xFF, 0, 0, 0), 0.16),
        }, new Point(0, 0), new Point(1, 0)));
        _miniFront = _waterFront;
        _miniBack = _waterBack;
        _waterHighlight = new Pen(Freeze(new LinearGradientBrush(Color.FromArgb(0xB0, 0xC9, 0xB8, 0xFF), Color.FromArgb(0xD0, 0xFF, 0xC2, 0xE0), 0)), 1.5) { LineJoin = PenLineJoin.Round };
        _waterHighlight.Freeze();
        _borderPen = new Pen(Freeze(new LinearGradientBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF), 90)), 1);
        _borderPen.Freeze();
        _accentRing = new Pen(Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0xD0, 0x7A, 0x5C, 0xFF), 0),
            new(Color.FromArgb(0x60, 0xB4, 0x4D, 0xFF), 0.5),
            new(Color.FromArgb(0xD0, 0xFF, 0x4F, 0xA3), 1),
        }, new Point(0, 0), new Point(1, 1))), 1.4);
        _accentRing.Freeze();
        _clutchRing = new Pen(Freeze(new LinearGradientBrush(Color.FromArgb(0xD0, 0xFF, 0x4F, 0x6D), Color.FromArgb(0x50, 0xFF, 0x8A, 0x4F), 0)), 1.4);
        _clutchRing.Freeze();
        _volumeBrush = Freeze(new LinearGradientBrush(Colors.White, Color.FromRgb(0xD4, 0xC6, 0xFF), 90));
    }

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new();

    /// <summary>A frozen brush per colour, reused across frames.</summary>
    private static SolidColorBrush B(Color color)
    {
        if (BrushCache.TryGetValue(color, out var b)) return b;
        if (BrushCache.Count > 512) BrushCache.Clear();
        b = new SolidColorBrush(color);
        b.Freeze();
        BrushCache[color] = b;
        return b;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double SmoothStep(double t) => t * t * (3 - 2 * t);
    private static double EaseOut(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
