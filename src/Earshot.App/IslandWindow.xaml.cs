using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Earshot.App.Island;

namespace Earshot.App;

/// <summary>
/// Hosts the floating island over everything (including borderless games). It never takes focus.
/// The window is per-pixel transparent, so clicks on the empty area around the pill fall through
/// to whatever is underneath; the pill itself takes hover and clicks. The window only exists on
/// screen while the island has something to show, so it costs nothing the rest of the time.
/// </summary>
public partial class IslandWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_LAYERED = 0x80000;
    private const int WS_EX_NOACTIVATE = 0x8000000;

    private readonly IslandController _controller;
    private readonly DispatcherTimer _hideTimer;
    private string _mode = "always";
    private string _position = "top";

    public IslandWindow(IslandController controller)
    {
        InitializeComponent();
        _controller = controller;
        Island.Controller = controller;
        Island.OpenRequested += (_, rect) => OpenRequested?.Invoke(this, rect);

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
            if (_controller.WantsOverlay(_mode) || Island.IsShowing) return;
            _hideTimer.Stop();
            Hide();
        };

        controller.Changed += (_, _) => Refresh();
        controller.KindMayHaveChanged += (_, _) => Refresh();
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.WorkArea)) Place();
        };
    }

    /// <summary>The user clicked the island. Carries the pill's rectangle in screen DIPs.</summary>
    public event EventHandler<Rect>? OpenRequested;

    /// <summary>Hides the pill while the dashboard morphs out of it.</summary>
    public void Suppress(double seconds) => Island.Suppress(seconds);

    public void Configure(string mode, string position)
    {
        _mode = mode;
        _position = position;
        Island.OverlayMode = mode;
        Island.AnchorBottom = position == "bottom";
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

    /// <summary>Where the resting pill sits on screen (DIPs), for the dashboard to pour back into.</summary>
    public Rect HomePill()
    {
        var area = SystemParameters.WorkArea;
        const double w = 190, h = OverlayIsland.CompactHeight;
        double x = area.Left + (area.Width - w) / 2;
        double y = _position == "bottom" ? area.Bottom - OverlayIsland.Edge - h : area.Top;
        return new Rect(x, y, w, h);
    }

    /// <summary>Top or bottom centre of the primary screen's work area.</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = _position == "bottom" ? area.Bottom - Height : area.Top;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
