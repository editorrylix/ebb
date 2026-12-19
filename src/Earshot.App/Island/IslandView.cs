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
    private double _sinceDraw;
    private Brush? _waterFront, _waterBack, _miniFront, _miniBack;
    private Pen? _waterHighlight, _borderPen;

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

    private const double ExpandedHeight = 288;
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

        // When only the ambient motion is running, 40 fps is plenty and halves the cost.
        _sinceDraw += dt;
        if (moving || _sinceDraw >= 1.0 / 40)
        {
            _sinceDraw = 0;
            InvalidateVisual();
        }

        if (moving || ambient) return true;
        _framesRequested = false;
        InvalidateVisual();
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
                var name = _text.Get(Trim(c.GameName, 26), 12.5, TextCache.TextSemi, White, s.Width - 90);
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
                var subText = _text.Get(sub, 12, TextCache.Text, Gray, s.Width - 74 - 100);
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
                var title = _text.Get(a.Title, 14, TextCache.TextSemi, White, s.Width - 90);
                dc.DrawText(title, new Point(tile.Right + 13, cy - 19));
                var sub = _text.Get(a.Subtitle, 12, TextCache.Text, Gray, s.Width - 90);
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
                IslandKind.Paused => (IslandController.Amber, "Earshot is paused", $"Your music plays untouched · {c.Hotkey} to resume"),
                IslandKind.Clutch => (IslandController.Red, "Clutch mode", $"Music held down · {c.ClutchHotkey} to release"),
                IslandKind.Listening or IslandKind.Ducking => (IslandController.Green, c.GameName, $"{c.PresetName} · music {VolumeText()} · click to expand"),
                _ => (Color.FromRgb(0x8E, 0x8E, 0x93), "Waiting for a game", $"Start any of your {c.GameCount} games and Earshot takes it from there"),
            };
            DrawDot(dc, new Point(s.Left + 30, cy), dot, pulse: live);
            var t = _text.Get(title, 15, TextCache.TextSemi, White, s.Width - 140);
            dc.DrawText(t, new Point(s.Left + 48, cy - 20));
            var st = _text.Get(sub, 12.5, TextCache.Text, Gray, s.Width - 80);
            dc.DrawText(st, new Point(s.Left + 48, cy + 1));
            if (live) DrawBars(dc, new Rect(s.Right - 50, cy - 8, 24, 16), Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF));
            else DrawEar(dc, new Point(s.Right - 38, cy));
            return;
        }

        // Water first, so everything else floats on top of it.
        double level = 0.06 + 0.28 * _level.Value;
        _water.Draw(dc, new Rect(s.Left, s.Top + s.Height * 0.3, s.Width, s.Height * 0.7), level / 0.7, 5.5,
            _waterFront!, _waterBack!, _waterHighlight!);

        double left = s.Left + 28, top = s.Top + 24;
        (Color chip, string chipText) = kind switch
        {
            IslandKind.Clutch => (IslandController.Red, "CLUTCH"),
            IslandKind.Ducking => (IslandController.Violet, "LOWERING MUSIC"),
            _ => (IslandController.Green, "LISTENING"),
        };
        DrawDot(dc, new Point(left + 4, top + 8), chip, pulse: true);
        var chipFt = _text.Get(chipText, 10.5, TextCache.TextSemi, chip);
        dc.DrawText(chipFt, new Point(left + 16, top + 8 - chipFt.Height / 2));

        var game = _text.Get(c.GameName, 26, TextCache.Display, White, s.Width * 0.55);
        dc.DrawText(game, new Point(left, top + 22));
        string elapsed = _session is { } ss && c.State == EngineState.Listening ? $" · {FormatDuration(ss.Duration)}" : "";
        var preset = _text.Get($"{c.PresetName} preset{elapsed}", 13, TextCache.Text, Gray, s.Width * 0.55);
        dc.DrawText(preset, new Point(left, top + 58));

        // Big volume number, right side.
        double gain = _level.Value;
        var vol = _text.Get($"{Math.Round(gain * 100):0}%", 50, TextCache.Hero, White);
        double right = s.Right - 28;
        dc.DrawText(vol, new Point(right - vol.Width, top - 8));
        double duck = c.Engine.CurrentDuckDb;
        var volSub = _text.Get(duck >= 0.5 ? $"music \u2212{duck:0.0} dB" : "music at your volume", 12, TextCache.Text,
            duck >= 0.5 ? IslandController.Violet : Gray);
        dc.DrawText(volSub, new Point(right - volSub.Width, top + 62));

        // Now playing, or what Earshot just heard.
        double rowY = top + 96;
        if (c.ShowNowPlaying && c.NowPlaying.HasTrack)
        {
            var art = new Rect(left, rowY, 42, 42);
            DrawArtwork(dc, art, 10);
            var tt = _text.Get(c.NowPlaying.Title ?? "", 13, TextCache.TextSemi, White, s.Width * 0.4);
            dc.DrawText(tt, new Point(art.Right + 12, rowY + 3));
            var ta = _text.Get(c.NowPlaying.Artist ?? "", 12, TextCache.Text, Gray, s.Width * 0.4);
            dc.DrawText(ta, new Point(art.Right + 12, rowY + 22));
        }
        else if (CueLine() is { } cueLine)
        {
            var cl = _text.Get(cueLine, 13, TextCache.TextSemi, White);
            dc.DrawText(cl, new Point(left, rowY + 12));
        }

        // Cue counters for this session, bottom right above the water.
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
                double itemW = 12 + num.Width + 5 + lab.Width;
                cx -= itemW;
                var col = IslandController.CueColor(cat);
                dc.DrawEllipse(B(col), null, new Point(cx + 3.5, rowY + 21), 3.5, 3.5);
                dc.DrawText(num, new Point(cx + 12, rowY + 21 - num.Height / 2));
                dc.DrawText(lab, new Point(cx + 12 + num.Width + 5, rowY + 21 - lab.Height / 2));
                cx -= 18;
            }
        }
    }

    // ================================================================== small pieces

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

    private void DrawDot(DrawingContext dc, Point at, Color color, bool pulse)
    {
        if (pulse && !ThemeService.ReduceMotion)
        {
            double t = (FrameTicker.Now % 1.8) / 1.8;
            byte ha = (byte)((1 - t) * 90);
            dc.DrawEllipse(B(Color.FromArgb(ha, color.R, color.G, color.B)), null, at, 4 + t * 7, 4 + t * 7);
        }
        dc.DrawEllipse(B(color), null, at, 4, 4);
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
        _waterFront = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0xA8, 0x8B, 0x76, 0xEC), 0),
            new(Color.FromArgb(0x58, 0x5B, 0x45, 0xC4), 0.5),
            new(Color.FromArgb(0x0A, 0x2C, 0x1F, 0x70), 1),
        }, 90));
        _waterBack = Freeze(new LinearGradientBrush(Color.FromArgb(0x48, 0x6E, 0x56, 0xCF), Color.FromArgb(0x00, 0x6E, 0x56, 0xCF), 90));
        _miniFront = _waterFront;
        _miniBack = _waterBack;
        _waterHighlight = new Pen(B(Color.FromArgb(0x90, 0xD6, 0xCC, 0xFF)), 1.4) { LineJoin = PenLineJoin.Round };
        _waterHighlight.Freeze();
        _borderPen = new Pen(B(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), 1);
        _borderPen.Freeze();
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
