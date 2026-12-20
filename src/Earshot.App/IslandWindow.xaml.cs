using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Earshot.App.Island;
using Earshot.App.Motion;
using Forms = System.Windows.Forms;

namespace Earshot.App;

/// <summary>
/// Hosts the floating island over everything (including borderless games). It never takes focus.
/// The window is per-pixel transparent, so clicks on the empty area around the pill fall through
/// to whatever is underneath; the pill itself takes hover, clicks and drags. The window only exists
/// on screen while the island has something to show, so it costs nothing the rest of the time.
/// </summary>
/// <remarks>
/// Placement is one point, the <em>anchor</em>: the top-centre of the compact pill, in screen DIPs.
/// Docked at the top of a screen it hangs there as a notch; docked at the bottom it sits above the
/// taskbar and opens upward; anywhere else it floats as a capsule, opening downward, or upward when
/// it is low on its screen. The window is positioned from the anchor, so the pill stays exactly
/// where it was put whichever way it opens.
/// </remarks>
public partial class IslandWindow : Window, IFrameAnimated
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_LAYERED = 0x80000;
    private const int WS_EX_NOACTIVATE = 0x8000000;

    /// <summary>Released this close to a screen's top or bottom edge, it docks there.</summary>
    private const double SnapDistance = 56;
    /// <summary>Released this close to a screen's centre line, it settles on it.</summary>
    private const double CentreSnap = 36;
    /// <summary>Room the expanded player needs either side of the anchor, so it is never cut off.</summary>
    private const double HalfExpanded = 186;
    /// <summary>Height the expanded island needs below (or above) the anchor.</summary>
    private const double ExpandedRoom = 270;

    private readonly IslandController _controller;
    private readonly DispatcherTimer _hideTimer;
    private string _mode = "always";
    private string _dock = "top";
    private Point? _saved;

    private Point _anchor;
    private Vector _grab;
    private readonly Spring _gx = new(0.32, 0.86), _gy = new(0.32, 0.86);
    private bool _gliding;

    public IslandWindow(IslandController controller)
    {
        InitializeComponent();
        _controller = controller;
        Island.Controller = controller;
        Island.OpenRequested += (_, rect) => OpenRequested?.Invoke(this, rect);
        Island.DragStarted += (_, cursor) => BeginDrag(cursor);
        Island.DragMoved += (_, cursor) => MoveDrag(cursor);
        Island.DragEnded += (_, cursor) => EndDrag(cursor);
        Island.HoldRequested += (_, _) => HoldRequested?.Invoke(this, EventArgs.Empty);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE);
        };

        // Once the island has collapsed, take the window off screen entirely.
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _hideTimer.Tick += (_, _) =>
        {
            if (_controller.WantsOverlay(_mode) || Island.IsShowing || Island.IsDragging || _gliding) return;
            _hideTimer.Stop();
            Hide();
        };

        controller.Changed += (_, _) => Refresh();
        controller.KindMayHaveChanged += (_, _) => Refresh();
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.WorkArea)) Place();
        };
        // Monitors added, removed or rearranged: re-home the island so it is never left off screen.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(Place);
    }

    /// <summary>The user clicked the island. Carries the pill's rectangle in screen DIPs.</summary>
    public event EventHandler<Rect>? OpenRequested;

    /// <summary>The user moved the island: dock ("top", "bottom" or "free") and anchor in screen DIPs.</summary>
    public event EventHandler<(string Dock, Point Anchor)>? PlacementChanged;

    /// <summary>The island's Hold button was pressed.</summary>
    public event EventHandler? HoldRequested;

    /// <summary>Hides the pill while the dashboard morphs out of it.</summary>
    public void Suppress(double seconds) => Island.Suppress(seconds);

    /// <param name="saved">The remembered anchor, or null for the centre of the primary screen.</param>
    public void Configure(string mode, string dock, Point? saved)
    {
        _mode = mode;
        _dock = dock is "top" or "bottom" or "left" or "right" or "free" ? dock : "top";
        _saved = saved;
        Island.OverlayMode = mode;
        Place();
        Refresh();
    }

    public void Refresh()
    {
        if (_controller.WantsOverlay(_mode))
        {
            if (!IsVisible)
            {
                Place();
                Show();
            }
            _hideTimer.Start();
        }
    }

    /// <summary>Where the resting pill sits on screen (DIPs), for the dashboard to grow from and pour back into.</summary>
    public Rect HomePill()
    {
        const double w = 190, h = OverlayIsland.CompactHeight, tw = OverlayIsland.TabWidth, th = OverlayIsland.TabHeight;
        return _dock switch
        {
            "bottom" => new Rect(_anchor.X - w / 2, _anchor.Y - h, w, h),
            "left" => new Rect(_anchor.X, _anchor.Y - th / 2, tw, th),
            "right" => new Rect(_anchor.X - tw, _anchor.Y - th / 2, tw, th),
            _ => new Rect(_anchor.X - w / 2, _anchor.Y, w, h),
        };
    }

    // ---------------------------------------------------------------- placement
    //
    // The anchor is the middle of the edge the compact pill rests against: the top-centre when docked at
    // the top (or floating), the bottom-centre at the bottom, and the left- or right-middle on a side.

    /// <summary>Puts the island where it was left, pulled back onto a screen if that screen is gone.</summary>
    private void Place()
    {
        if (Island.IsDragging) return;
        var primary = WorkArea(null);
        var wanted = _saved ?? new Point(primary.Left + primary.Width / 2, primary.Top);
        StopGlide();
        _anchor = Clamp(_dock, wanted);
        ApplyLayout();
        PositionWindow();
    }

    /// <summary>Keeps an anchor on its screen (the nearest one if its monitor is gone) with room to expand.</summary>
    private Point Clamp(string dock, Point anchor)
    {
        // Look a little inside the edge, so a point exactly on a boundary belongs to the right monitor.
        var probe = dock switch
        {
            "bottom" => anchor + new Vector(0, -4),
            "right" => anchor + new Vector(-4, 0),
            _ => anchor + new Vector(0, 4),
        };
        var area = WorkArea(probe);
        double halfW = Math.Min(HalfExpanded, area.Width / 2), halfH = Math.Min(Height / 2, area.Height / 2);
        double x = Math.Clamp(anchor.X, area.Left + halfW, Math.Max(area.Left + halfW, area.Right - halfW));
        double y = Math.Clamp(anchor.Y, area.Top + halfH, Math.Max(area.Top + halfH, area.Bottom - halfH));
        double centreX = area.Left + area.Width / 2, centreY = area.Top + area.Height / 2;
        if (Math.Abs(x - centreX) < CentreSnap) x = centreX;
        if (Math.Abs(y - centreY) < CentreSnap) y = centreY;
        return dock switch
        {
            "top" => new Point(x, area.Top),
            "bottom" => new Point(x, area.Bottom),
            "left" => new Point(area.Left, y),
            "right" => new Point(area.Right, y),
            _ => new Point(x, Math.Clamp(anchor.Y, area.Top + 8, area.Bottom - OverlayIsland.Edge - OverlayIsland.CompactHeight)),
        };
    }

    /// <summary>Which edge a pill dropped with its centre at <paramref name="centre"/> docks to, if any.</summary>
    private string NearestEdge(Point centre)
    {
        var area = WorkArea(centre);
        var distances = new (string Dock, double D)[]
        {
            ("top", centre.Y - area.Top),
            ("bottom", area.Bottom - centre.Y),
            ("left", centre.X - area.Left),
            ("right", area.Right - centre.X),
        };
        var nearest = distances.MinBy(d => d.D);
        return nearest.D < SnapDistance + OverlayIsland.CompactHeight / 2 ? nearest.Dock : "free";
    }

    private bool GrowsUp
    {
        get
        {
            if (Island.IsDragging || _dock != "free") return false;
            var area = WorkArea(_anchor);
            return _anchor.Y + ExpandedRoom > area.Bottom;
        }
    }

    private static IslandDock ToDock(string dock) => dock switch
    {
        "top" => IslandDock.Top,
        "bottom" => IslandDock.Bottom,
        "left" => IslandDock.Left,
        "right" => IslandDock.Right,
        _ => IslandDock.None,
    };

    private void ApplyLayout()
    {
        Island.Dock = ToDock(_dock);
        Island.GrowUp = GrowsUp;
    }

    /// <summary>Window position that puts the compact pill on <paramref name="anchor"/> for <paramref name="dock"/>.</summary>
    private Point WindowFor(string dock, Point anchor, bool growUp) => dock switch
    {
        "bottom" => new Point(anchor.X - Width / 2, anchor.Y - Height),
        "left" => new Point(anchor.X, anchor.Y - Height / 2),
        "right" => new Point(anchor.X - Width, anchor.Y - Height / 2),
        "free" when growUp => new Point(anchor.X - Width / 2, anchor.Y - (Height - OverlayIsland.Edge - OverlayIsland.CompactHeight)),
        _ => new Point(anchor.X - Width / 2, anchor.Y),
    };

    /// <summary>Centre of the compact pill on screen, for keeping it still while its layout changes.</summary>
    private static Point PillCentre(string dock, Point anchor) => dock switch
    {
        "bottom" => new Point(anchor.X, anchor.Y - OverlayIsland.CompactHeight / 2),
        "left" => new Point(anchor.X + OverlayIsland.TabWidth / 2, anchor.Y),
        "right" => new Point(anchor.X - OverlayIsland.TabWidth / 2, anchor.Y),
        _ => new Point(anchor.X, anchor.Y + OverlayIsland.CompactHeight / 2),
    };

    private void PositionWindow()
    {
        var at = WindowFor(Island.IsDragging ? "free" : _dock, _anchor, Island.GrowUp);
        Left = at.X;
        Top = at.Y;
    }

    // ---------------------------------------------------------------- dragging

    private void BeginDrag(Point cursor)
    {
        StopGlide();
        // Lifted off whatever edge it was on, it becomes a floating capsule centred under the pointer.
        _grab = new Vector(0, -OverlayIsland.CompactHeight / 2);
        _anchor = cursor + _grab;
        ApplyLayout();
        PositionWindow();
    }

    private void MoveDrag(Point cursor)
    {
        // Follows the pointer 1:1, kept loosely inside the desktop so it can't be lost off its edges.
        var desktop = Desktop();
        var a = cursor + _grab;
        _anchor = new Point(Math.Clamp(a.X, desktop.Left + 40, desktop.Right - 40), Math.Clamp(a.Y, desktop.Top, desktop.Bottom - OverlayIsland.CompactHeight));
        PositionWindow();
    }

    private void EndDrag(Point cursor)
    {
        var dropped = PillCentre("free", _anchor);
        string dock = NearestEdge(dropped);
        var anchor = Clamp(dock, dock == "free" ? _anchor : dropped);
        _dock = dock;
        _anchor = anchor;
        ApplyLayout();

        // Glide the window from where the pill was let go into its resting place: a soft snap, not a
        // teleport. It starts offset so the pill, now in its new layout, is still exactly under the drop.
        var target = WindowFor(dock, anchor, Island.GrowUp);
        var start = target + (dropped - PillCentre(dock, anchor));
        _gx.Snap(start.X);
        _gy.Snap(start.Y);
        _gx.Target = target.X;
        _gy.Target = target.Y;
        Left = start.X;
        Top = start.Y;
        _gliding = true;
        FrameTicker.Request(this);

        _saved = anchor;
        PlacementChanged?.Invoke(this, (dock, anchor));
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        if (!_gliding) return false;
        bool moving = _gx.Step(dt) | _gy.Step(dt);
        Left = _gx.Value;
        Top = _gy.Value;
        if (!moving) _gliding = false;
        return moving;
    }
    private void StopGlide()
    {
        if (!_gliding) return;
        _gliding = false;
        FrameTicker.Cancel(this);
    }

    // ---------------------------------------------------------------- screens

    /// <summary>The work area (screen minus taskbar) of the monitor containing <paramref name="dip"/>, or the nearest one.</summary>
    private Rect WorkArea(Point? dip)
    {
        double scale = Scale();
        var screen = dip is { } p
            ? Forms.Screen.FromPoint(new System.Drawing.Point((int)(p.X * scale), (int)(p.Y * scale)))
            : Forms.Screen.PrimaryScreen;
        var wa = (screen ?? Forms.Screen.PrimaryScreen)!.WorkingArea;
        return new Rect(wa.Left / scale, wa.Top / scale, wa.Width / scale, wa.Height / scale);
    }

    /// <summary>The whole virtual desktop across all monitors, in DIPs.</summary>
    private Rect Desktop()
    {
        double scale = Scale();
        var v = Forms.SystemInformation.VirtualScreen;
        return new Rect(v.Left / scale, v.Top / scale, v.Width / scale, v.Height / scale);
    }

    private double Scale()
    {
        var source = PresentationSource.FromVisual(this);
        double s = source?.CompositionTarget?.TransformToDevice.M11 ?? VisualTreeHelper.GetDpi(this).DpiScaleX;
        return s > 0 ? s : 1;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
