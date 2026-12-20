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

    /// <summary>Hides the pill while the dashboard morphs out of it.</summary>
    public void Suppress(double seconds) => Island.Suppress(seconds);

    /// <param name="saved">The remembered anchor, or null for the centre of the primary screen.</param>
    public void Configure(string mode, string dock, Point? saved)
    {
        _mode = mode;
        _dock = dock is "top" or "bottom" or "free" ? dock : "top";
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
        const double w = 190;
        return new Rect(_anchor.X - w / 2, _anchor.Y, w, OverlayIsland.CompactHeight);
    }

    // ---------------------------------------------------------------- placement

    /// <summary>Puts the island where it was left, pulled back onto a screen if that screen is gone.</summary>
    private void Place()
    {
        if (Island.IsDragging) return;
        var primary = WorkArea(null);
        var wanted = _saved ?? new Point(primary.Left + primary.Width / 2, primary.Top);
        var (dock, anchor) = Settle(_dock, wanted);
        _dock = dock;
        StopGlide();
        _anchor = anchor;
        ApplyLayout();
        PositionWindow();
    }

    /// <summary>
    /// Decides where a pill dropped (or remembered) at <paramref name="wanted"/> comes to rest: docked to
    /// its screen's top or bottom edge if it is near one (or was docked there), otherwise floating, kept
    /// far enough inside the screen that the expanded island always fits.
    /// </summary>
    private (string Dock, Point Anchor) Settle(string dock, Point wanted)
    {
        var area = WorkArea(wanted);
        double h = OverlayIsland.CompactHeight;
        double minX = area.Left + Math.Min(HalfExpanded, area.Width / 2), maxX = area.Right - Math.Min(HalfExpanded, area.Width / 2);
        double x = Math.Clamp(wanted.X, minX, Math.Max(minX, maxX));
        double centre = area.Left + area.Width / 2;
        if (Math.Abs(x - centre) < CentreSnap) x = centre;

        if (dock == "top" || wanted.Y - area.Top < SnapDistance && dock != "bottom")
            return ("top", new Point(x, area.Top));
        double bottomY = area.Bottom - OverlayIsland.Edge - h;
        if (dock == "bottom" || bottomY - wanted.Y < SnapDistance)
            return ("bottom", new Point(x, bottomY));
        double y = Math.Clamp(wanted.Y, area.Top + 8, bottomY);
        return ("free", new Point(x, y));
    }

    private bool GrowsUp
    {
        get
        {
            if (Island.IsDragging) return false;
            if (_dock == "bottom") return true;
            if (_dock == "top") return false;
            var area = WorkArea(_anchor);
            return _anchor.Y + ExpandedRoom > area.Bottom;
        }
    }

    private void ApplyLayout()
    {
        Island.Notch = _dock == "top";
        Island.GrowUp = GrowsUp;
    }

    /// <summary>Moves the window so the compact pill's top-centre lands on the anchor.</summary>
    private void PositionWindow()
    {
        double pillTop = Island.GrowUp ? Height - OverlayIsland.Edge - OverlayIsland.CompactHeight : 0;
        Left = _anchor.X - Width / 2;
        Top = _anchor.Y - pillTop;
    }

    // ---------------------------------------------------------------- dragging

    private void BeginDrag(Point cursor)
    {
        StopGlide();
        _grab = _anchor - cursor;
        ApplyLayout(); // lifts off: capsule, opening downward while carried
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
        var dropped = _anchor;
        var (dock, target) = Settle("free", dropped);
        _dock = dock;
        ApplyLayout();
        PositionWindow(); // new layout, same spot: the pill doesn't jump when it changes which way it opens

        // Glide the last stretch into place: a soft snap, not a teleport.
        _gx.Snap(dropped.X);
        _gy.Snap(dropped.Y);
        _gx.Target = target.X;
        _gy.Target = target.Y;
        _gliding = true;
        FrameTicker.Request(this);

        _saved = target;
        PlacementChanged?.Invoke(this, (dock, target));
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        if (!_gliding) return false;
        bool moving = _gx.Step(dt) | _gy.Step(dt);
        _anchor = new Point(_gx.Value, _gy.Value);
        PositionWindow();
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
