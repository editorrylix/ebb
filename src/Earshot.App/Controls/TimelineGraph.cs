using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;

namespace Earshot.App.Controls;

/// <summary>
/// The live picture of the last few seconds: game activity (soft grey bars), music volume
/// (violet curve that dips when Earshot ducks) and the cues behind each dip (coloured pips).
/// </summary>
public sealed class TimelineGraph : FrameworkElement, Motion.IFrameAnimated
{
    private const double WindowSeconds = 12;
    private const double DuckScaleDb = 24;
    private const double GameFloorDb = -66;

    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI Variable Text, Segoe UI"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private Brush _labelBrush = null!;
    private Brush _gameBrush = null!;
    private Pen _gridPen = null!;
    private Pen _basePen = null!;
    private Pen _curvePen = null!;
    private Brush _areaBrush = null!;
    private Brush _nowHalo = null!;
    private Brush _nowDot = null!;
    private Pen _nowRing = null!;
    private readonly Dictionary<Color, Brush> _cueBrushes = new();

    /// <summary>Rebuilds pens and brushes from the current theme palette.</summary>
    private void BuildPalette()
    {
        var accent = Services.ThemeService.Color("Accent", Color.FromRgb(0x6E, 0x56, 0xCF));
        var ink = Services.ThemeService.Color("Text", Color.FromRgb(0x09, 0x09, 0x0B));
        var line = Services.ThemeService.Color("Border", Color.FromRgb(0xE8, 0xE5, 0xDF));
        var surface = Services.ThemeService.Color("SurfaceSolid", Colors.White);
        _accent = accent;
        _gradientPenWidth = -1;
        _labelBrush = Freeze(new SolidColorBrush(Services.ThemeService.Color("Text3", Color.FromRgb(0xA2, 0x9E, 0x96))));
        _gameBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x22, ink.R, ink.G, ink.B)));
        _gridPen = Freeze(new Pen(Freeze(new SolidColorBrush(line)), 1) { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) });
        _basePen = Freeze(new Pen(Freeze(new SolidColorBrush(line)), 1));
        _curvePen = Freeze(new Pen(Freeze(new SolidColorBrush(accent)), 2.2)
            { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        _areaBrush = Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x34, accent.R, accent.G, accent.B), 0),
            new(Color.FromArgb(0x00, accent.R, accent.G, accent.B), 1),
        }, 90));
        _nowHalo = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0x4F, 0xA3)));
        _nowDot = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x4F, 0xA3)));
        _nowRing = Freeze(new Pen(Freeze(new SolidColorBrush(surface)), 2));
        _cueBrushes.Clear();
        InvalidateVisual();
    }

    private Color _accent;
    private Pen? _gradientPen;
    private double _gradientPenWidth = -1;

    /// <summary>
    /// The volume line in the accent gradient (violet into pink, oldest to newest). Absolute
    /// coordinates, because a flat line has a zero-height box that a relative gradient can't paint.
    /// </summary>
    private Pen GradientPen(double width)
    {
        if (_gradientPen is not null && Math.Abs(width - _gradientPenWidth) < 0.5) return _gradientPen;
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x60, _accent.R, _accent.G, _accent.B), 0),
            new(_accent, 0.45),
            new(Color.FromRgb(0xFF, 0x4F, 0xA3), 1),
        }, new Point(0, 0), new Point(Math.Max(1, width), 0)) { MappingMode = BrushMappingMode.Absolute };
        brush.Freeze();
        _gradientPen = Freeze(new Pen(brush, 2.4) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        _gradientPenWidth = width;
        return _gradientPen;
    }

    private Brush CueBrush(Color c)
    {
        if (_cueBrushes.TryGetValue(c, out var b)) return b;
        if (_cueBrushes.Count > 400) _cueBrushes.Clear();
        b = Freeze(new SolidColorBrush(c));
        _cueBrushes[c] = b;
        return b;
    }

    private double _lastRender;
    private List<TimelinePoint> _points = new();
    private List<CueEvent> _cues = new();
    private double _now;

    public TimelineGraph()
    {
        Loaded += (_, _) => Wake();
        Unloaded += (_, _) => Motion.FrameTicker.Cancel(this);
        IsVisibleChanged += (_, _) => Wake();
        SnapsToDevicePixels = true;
        BuildPalette();
        Services.ThemeService.Changed += (_, _) => BuildPalette();
    }

    public AdaptiveAudioEngine? Engine { get; set; }

    public static Color CategoryColor(CueCategory category) => category switch
    {
        CueCategory.Footstep => Color.FromRgb(0xE8, 0xA2, 0x3A),
        CueCategory.Voice => Color.FromRgb(0x14, 0xA3, 0xA0),
        CueCategory.Utility => Color.FromRgb(0x4C, 0x7F, 0xE0),
        CueCategory.Impact => Color.FromRgb(0xE2, 0x55, 0x7A),
        _ => Colors.Gray,
    };

    private bool _ticking;

    private void Wake()
    {
        if (_ticking || !IsVisible || !IsLoaded) return;
        _ticking = true;
        Motion.FrameTicker.Request(this);
    }

    bool Motion.IFrameAnimated.OnFrame(double dt)
    {
        if (Engine is null || !IsVisible)
        {
            _ticking = false;
            return false;
        }

        double now = Engine.Now;
        _lastRender = now;
        _now = now;
        Engine.CopyTimeline(now - WindowSeconds - 0.5, _points);
        Engine.CopyCues(now - WindowSeconds - 0.5, _cues);
        InvalidateVisual();

        // Every frame only while the music is actually moving; a steady line scrolls fine at 20 fps,
        // a silent one needs two frames a second, and behind other windows 10 fps is plenty. Between
        // frames the render loop is left alone (see FrameTicker).
        bool busy = Engine.CurrentDuckDb > 0.05 || (_cues.Count > 0 && now - _cues[^1].Time < 1.5);
        double interval = IsQuiet() ? 0.5 : busy ? 0 : 1.0 / 20;
        if (System.Windows.Window.GetWindow(this) is { IsActive: false }) interval = Math.Max(interval, 0.1);
        if (interval == 0) return true;
        _ticking = false;
        Motion.FrameTicker.RequestAfter(this, interval);
        return false;
    }

    private bool IsQuiet()
    {
        if (_cues.Count > 0 || Engine!.CurrentDuckDb > 0.05 || Engine.GameLevelDb > -90) return false;
        foreach (var p in _points)
            if (p.DuckDb > 0.05 || p.GameLevelDb > -90) return false;
        return true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 40) return;

        const double labelBand = 20;
        const double right = 44; // room for dB labels
        double plotW = w - right;
        double plotH = h - labelBand;
        double top = 8;
        double curveRange = plotH - top - 10;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

        for (int db = 0; db <= 18; db += 6)
        {
            double y = Math.Round(top + db / DuckScaleDb * curveRange) + 0.5;
            dc.DrawLine(db == 0 ? _basePen : _gridPen, new Point(0, y), new Point(plotW, y));
            DrawText(dc, db == 0 ? "Full" : $"-{db} dB", new Point(w, y - 8), TextAlignment.Right);
        }

        double X(double t) => plotW - (_now - t) / WindowSeconds * plotW;
        double CurveY(double duckDb) => top + Math.Min(duckDb, DuckScaleDb) / DuckScaleDb * curveRange;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, plotW + 10, h)));

        if (_points.Count > 1)
        {
            // Game activity as thin rounded bars rising from the bottom.
            double barStep = Math.Max(4, plotW / 120);
            double nextBar = double.NegativeInfinity;
            float peakInBar = -120;
            foreach (var p in _points)
            {
                double x = X(p.Time);
                peakInBar = Math.Max(peakInBar, p.GameLevelDb);
                if (x < nextBar) continue;
                double level = Math.Clamp((peakInBar - GameFloorDb) / -GameFloorDb, 0, 1);
                if (level > 0.01)
                {
                    double barH = level * plotH * 0.5;
                    double bw = Math.Max(2, barStep * 0.5);
                    dc.DrawRoundedRectangle(_gameBrush, null, new Rect(x - bw / 2, plotH - barH, bw, barH), bw / 2, bw / 2);
                }
                nextBar = x + barStep;
                peakInBar = -120;
            }

            var curve = new StreamGeometry();
            var area = new StreamGeometry();
            using (var c = curve.Open())
            using (var a = area.Open())
            {
                var first = new Point(Math.Max(0, X(_points[0].Time)), CurveY(_points[0].DuckDb));
                c.BeginFigure(first, false, false);
                a.BeginFigure(new Point(first.X, top), true, true);
                a.LineTo(first, false, false);
                double lastX = first.X;
                foreach (var p in _points)
                {
                    var pt = new Point(X(p.Time), CurveY(p.DuckDb));
                    if (pt.X - lastX < 1.2) continue;
                    c.LineTo(pt, true, true);
                    a.LineTo(pt, false, false);
                    lastX = pt.X;
                }
                a.LineTo(new Point(lastX, top), false, false);
            }
            curve.Freeze();
            area.Freeze();

            // The shaded band shows how much was taken away from the music.
            dc.DrawGeometry(_areaBrush, null, area);
            dc.DrawGeometry(null, GradientPen(plotW), curve);

            var last = _points[^1];
            var nowPt = new Point(X(last.Time), CurveY(last.DuckDb));
            dc.DrawEllipse(_nowHalo, null, nowPt, 8, 8);
            dc.DrawEllipse(_nowDot, _nowRing, nowPt, 4.5, 4.5);
        }

        foreach (var cue in _cues)
        {
            double x = X(cue.Time);
            if (x < 0) continue;
            var color = CategoryColor(cue.Category);
            double importance = Math.Clamp(cue.Importance, 0, 1);
            double r = 2.5 + importance * 3;
            double age = _now - cue.Time;
            double y = plotH - 6;
            byte haloAlpha = (byte)(Math.Clamp(1 - age / 1.2, 0, 1) * 70);
            if (haloAlpha > 4)
                dc.DrawEllipse(CueBrush(Color.FromArgb(haloAlpha, color.R, color.G, color.B)), null, new Point(x, y), r + 6, r + 6);
            byte alpha = (byte)(importance > 0.02 ? 255 : 90);
            dc.DrawEllipse(CueBrush(Color.FromArgb(alpha, color.R, color.G, color.B)), _nowRing, new Point(x, y), r, r);
        }

        dc.Pop();

        DrawText(dc, $"{WindowSeconds:0}s ago", new Point(0, h - 15), TextAlignment.Left);
        DrawText(dc, "now", new Point(plotW, h - 15), TextAlignment.Right);

        dc.Pop();
    }

    private void DrawText(DrawingContext dc, string text, Point at, TextAlignment align)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelFace, 10.5,
            _labelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip) { TextAlignment = align };
        dc.DrawText(ft, at);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
