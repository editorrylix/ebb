using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Earshot.App.Services;

/// <summary>
/// Light and dark appearance. Follows the Windows app theme unless the user picks one, swaps the
/// palette dictionary live, and tells drawn controls (graphs, island) to repaint.
/// </summary>
public static class ThemeService
{
    private static readonly Uri LightUri = new("pack://application:,,,/Earshot;component/Themes/Light.xaml");
    private static readonly Uri DarkUri = new("pack://application:,,,/Earshot;component/Themes/Dark.xaml");
    private static string _mode = "system";
    private static bool _initialized;
    private static readonly List<WeakReference<Window>> Windows = new();

    public static bool IsDark { get; private set; }

    /// <summary>True when Windows asks apps to tone motion down (Settings → Accessibility → Animation effects).</summary>
    public static bool ReduceMotion => !SystemParameters.ClientAreaAnimation;

    public static event EventHandler? Changed;

    public static void Initialize(string mode)
    {
        _mode = mode;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Color)
                Application.Current?.Dispatcher.BeginInvoke(Update);
        };
        Update();
    }

    public static void SetMode(string mode)
    {
        _mode = mode;
        Update();
    }

    /// <summary>Keeps a window's title bar and border in step with the theme.</summary>
    public static void Track(Window window)
    {
        Windows.Add(new WeakReference<Window>(window));
        if (window.IsLoaded || new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyFrame(window);
        else window.SourceInitialized += (_, _) => ApplyFrame(window);
    }

    public static Color Color(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is SolidColorBrush b ? b.Color : fallback;

    public static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    private static void Update()
    {
        bool dark = _mode == "dark" || (_mode == "system" && SystemPrefersDark());
        if (_initialized && dark == IsDark) return;
        _initialized = true;
        IsDark = dark;

        var merged = Application.Current.Resources.MergedDictionaries;
        merged[0] = new ResourceDictionary { Source = dark ? DarkUri : LightUri };

        foreach (var weak in Windows.ToArray())
        {
            if (weak.TryGetTarget(out var w)) ApplyFrame(w);
            else Windows.Remove(weak);
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyFrame(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
