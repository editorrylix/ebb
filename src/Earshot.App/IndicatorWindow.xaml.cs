using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Earshot.App.ViewModels;

namespace Earshot.App;

/// <summary>
/// A small dark pill near the bottom of the screen that shows Earshot is listening and how far
/// the music is lowered. It never takes focus and clicks pass straight through it to the game.
/// </summary>
public partial class IndicatorWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_LAYERED = 0x80000;
    private const int WS_EX_NOACTIVATE = 0x8000000;

    public IndicatorWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Bars.Engine = viewModel.Engine;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE);
        };
        SizeChanged += (_, _) => Place();
    }

    private bool _wanted;

    public void ShowIndicator()
    {
        if (_wanted) return;
        _wanted = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            Place();
        }
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)));
    }

    public void HideIndicator()
    {
        if (!_wanted) return;
        _wanted = false;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) =>
        {
            if (_wanted) return;
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Hide();
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Bottom centre of the primary screen, just above the taskbar.</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight - 8;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
