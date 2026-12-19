using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Earshot.App.Island;

namespace Earshot.App;

/// <summary>
/// Hosts the floating island over everything (including borderless games). It never takes focus,
/// clicks pass straight through, and the window only exists on screen while the island has
/// something to show, so it costs nothing the rest of the time.
/// </summary>
public partial class IslandWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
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

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE);
        };

        // Once the island has collapsed, take the window off screen entirely.
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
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
