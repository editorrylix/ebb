using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Earshot.App.Services;
using Earshot.App.ViewModels;
using Earshot.Core.Engine;
using Earshot.Core.Settings;

namespace Earshot.App;

public partial class App : Application
{
    private const string MutexName = @"Local\Earshot.SingleInstance";
    private const string ShowEventName = @"Local\Earshot.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private string _showEventName = ShowEventName;
    private SettingsStore _store = null!;
    private AppSettings _settings = null!;
    private AdaptiveAudioEngine? _engine;
    private MainViewModel _viewModel = null!;
    private TrayIcon? _tray;
    private HotkeyService? _hotkey;
    private MainWindow? _window;
    private IslandWindow? _island;
    private bool _shownTrayHint;
    private int _shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // One Ebb at a time: a second launch just brings the first one forward. A run against
        // a separate --data folder is its own instance, so demos and tests never disturb the real one.
        int recordIndex = Array.FindIndex(e.Args, a => a.Equals("--record-island", StringComparison.OrdinalIgnoreCase));
        if (recordIndex >= 0 && recordIndex + 1 < e.Args.Length)
        {
            // Offscreen frame sequences for the demo video: no window, no engine, no audio.
            try { Island.IslandRecorder.Record(e.Args[recordIndex + 1]); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(e.Args[recordIndex + 1], "record-error.txt"), ex.ToString()); }
            Shutdown();
            return;
        }
        int snapshotIndex = Array.FindIndex(e.Args, a => a.Equals("--snapshot-island", StringComparison.OrdinalIgnoreCase));
        if (snapshotIndex >= 0 && snapshotIndex + 1 < e.Args.Length)
        {
            // Offscreen test render: no window, no engine, no hotkeys. Exits when done.
            try { Island.IslandSnapshots.Render(e.Args[snapshotIndex + 1]); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(e.Args[snapshotIndex + 1], "snapshot-error.txt"), ex.ToString()); }
            Shutdown();
            return;
        }

        int uiIndex = Array.FindIndex(e.Args, a => a.Equals("--snapshot-ui", StringComparison.OrdinalIgnoreCase));
        if (uiIndex >= 0 && uiIndex + 1 < e.Args.Length)
        {
            SnapshotPages(e.Args, e.Args[uiIndex + 1]);
            return;
        }

        int dataIndex = Array.FindIndex(e.Args, a => a.Equals("--data", StringComparison.OrdinalIgnoreCase));
        string instance = dataIndex >= 0 && dataIndex + 1 < e.Args.Length
            ? "." + (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(e.Args[dataIndex + 1]))
            : "";
        _showEventName = ShowEventName + instance;
        _mutex = new Mutex(true, MutexName + instance, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(_showEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }

        base.OnStartup(e);
        HookCrashHandlers();

        // --data <folder> runs against a separate settings folder (used for testing and demos).
        int dataArg = Array.FindIndex(e.Args, a => a.Equals("--data", StringComparison.OrdinalIgnoreCase));
        _store = dataArg >= 0 && dataArg + 1 < e.Args.Length ? new SettingsStore(e.Args[dataArg + 1]) : new SettingsStore();
        _settings = _store.Load();
        if (dataArg < 0) StartupService.Sync(_settings.LaunchAtStartup); // test copies never touch the registry

        int themeArg = Array.FindIndex(e.Args, a => a.Equals("--theme", StringComparison.OrdinalIgnoreCase));
        ThemeService.Initialize(themeArg >= 0 && themeArg + 1 < e.Args.Length ? e.Args[themeArg + 1] : _settings.Theme);

        _engine = new AdaptiveAudioEngine(_store.Directory);
        _engine.Start(_settings);

        _hotkey = new HotkeyService();
        _hotkey.Pressed += (_, name) =>
        {
            if (name == "toggle") _viewModel.ToggleEnabledCommand.Execute(null);
            else if (name == "clutch") _viewModel.ToggleClutchCommand.Execute(null);
        };
        _hotkey.Register("toggle", _settings.ToggleHotkey);
        _hotkey.Register("clutch", _settings.ClutchHotkey);

        _viewModel = new MainViewModel(_engine, _store, _settings, (name, gesture) => _hotkey.Register(name, gesture));

        _tray = new TrayIcon(_settings.ToggleHotkey);
        _tray.OpenRequested += (_, _) => OpenFromHome();
        _tray.ToggleRequested += (_, _) => _viewModel.ToggleEnabledCommand.Execute(null);
        _tray.ClutchRequested += (_, _) => _viewModel.ToggleClutchCommand.Execute(null);
        _tray.PresetRequested += (_, id) =>
        {
            var preset = _viewModel.Presets.FirstOrDefault(p => p.Id == id);
            if (preset is not null) _viewModel.CurrentPreset = preset;
        };
        _tray.MenuOpening += (_, _) => UpdateTray();
        _tray.QuitRequested += (_, _) => Quit();
        _engine.StatusChanged += (_, _) => Dispatcher.BeginInvoke(UpdateTray);
        _viewModel.EnabledChanged += (_, _) => UpdateTray();
        UpdateTray();

        // The island window is built the first time it has to appear: any WPF visual, even unseen,
        // makes WPF load Direct3D and the GPU driver (~10-45 MB), which a tray app at rest can skip.
        _viewModel.Island.Changed += (_, _) => ShowIslandIfWanted();
        _viewModel.Island.KindMayHaveChanged += (_, _) => ShowIslandIfWanted();
        // Test hooks: a fake track (nothing plays) and the island held open as if hovered.
        if (e.Args.Contains("--demo-music", StringComparer.OrdinalIgnoreCase)) _viewModel.NowPlaying.StartDemo();
        Island.OverlayIsland.ForceExpanded = e.Args.Contains("--demo-island-expanded", StringComparer.OrdinalIgnoreCase);
        _viewModel.IslandSettingsChanged += (_, _) =>
        {
            _island?.Configure(_settings.IslandMode, _settings.IslandPosition, _viewModel.IslandAnchor);
            ShowIslandIfWanted();
        };
        ShowIslandIfWanted();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _showEventName);
        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
            {
                if (Volatile.Read(ref _shuttingDown) == 1) return;
                Dispatcher.BeginInvoke(OpenFromHome);
            }
        }) { IsBackground = true, Name = "Ebb single-instance listener" };
        listener.Start();

        int pageArg = Array.FindIndex(e.Args, a => a.Equals("--page", StringComparison.OrdinalIgnoreCase));
        if (pageArg >= 0 && pageArg + 1 < e.Args.Length && new[] { "Home", "Games", "Presets", "Music", "Settings" }.FirstOrDefault(p => p.Equals(e.Args[pageArg + 1], StringComparison.OrdinalIgnoreCase)) is { } page)
            _viewModel.Page = page;

        bool minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase) || _settings.StartMinimized;
        if (!minimized) ShowMainWindow();
    }

    /// <summary>The island was clicked: the dashboard morphs out of it (or comes forward if it is already open).</summary>
    private void OpenFromIsland(Rect pill)
    {
        if (_morphing) return;
        EnsureMainWindow();
        var window = _window!;
        var area = SystemParameters.WorkArea;

        // Already open behind other windows: it still grows out of the island, then comes forward.
        if (window.IsVisible && window.WindowState != WindowState.Minimized)
        {
            if (window.IsActive) return;
            var current = window.WindowState == WindowState.Maximized
                ? area
                : new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight);
            var shot = Island.MorphWindow.Snapshot(window, current.Size);
            _island?.Suppress(1.1);
            _morphing = true;
            Island.MorphWindow.Play(pill, current, shot, BackgroundOf(window), () =>
            {
                _morphing = false;
                window.Activate();
            }, Services.ThemeService.ReduceMotion);
            return;
        }

        // Minimised: the window is restored only once the morph lands (without Windows' own animation),
        // so it doesn't pop up underneath first. Its last position is in RestoreBounds.
        if (window.WindowState == WindowState.Minimized && !window.RestoreBounds.IsEmpty)
        {
            window.Left = window.RestoreBounds.Left;
            window.Top = window.RestoreBounds.Top;
        }

        double width = Math.Min(window.Width, area.Width), height = Math.Min(window.Height, area.Height);
        double left = double.IsNaN(window.Left) || window.Left < area.Left - width + 40 || window.Left > area.Right - 40
            ? area.Left + (area.Width - width) / 2 : window.Left;
        double top = double.IsNaN(window.Top) || window.Top < area.Top || window.Top > area.Bottom - 40
            ? area.Top + (area.Height - height) / 2 : window.Top;
        var target = window.WindowState == WindowState.Maximized ? area : new Rect(left, top, width, height);

        var snapshot = Island.MorphWindow.Snapshot(window, target.Size);
        var end = BackgroundOf(window);
        _island?.Suppress(1.1);
        _morphing = true;
        Island.MorphWindow.Play(pill, target, snapshot, end, () =>
        {
            _morphing = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            if (window.WindowState == WindowState.Normal)
            {
                window.Left = target.Left;
                window.Top = target.Top;
            }
            // The morph already was the opening animation; skip Windows' own fade-in this once.
            SetTransitions(window, enabled: false);
            ShowMainWindow();
            var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            restore.Tick += (_, _) => { restore.Stop(); SetTransitions(window, enabled: true); };
            restore.Start();
        }, Services.ThemeService.ReduceMotion);
    }

    private bool _morphing;

    private IslandWindow EnsureIsland()
    {
        if (_island is not null) return _island;
        var island = _island = new IslandWindow(_viewModel!.Island);
        island.Configure(_settings.IslandMode, _settings.IslandPosition, _viewModel.IslandAnchor);
        island.OpenRequested += (_, rect) => OpenFromIsland(rect);
        island.HoldRequested += (_, _) => _viewModel.ToggleClutchCommand.Execute(null);
        island.PlacementChanged += (_, placed) => _viewModel.SetIslandPlacement(placed.Dock, placed.Anchor.X, placed.Anchor.Y);
        return island;
    }

    private void ShowIslandIfWanted()
    {
        if (_island is null && _viewModel!.Island.WantsOverlay(_settings.IslandMode)) EnsureIsland();
    }

    /// <summary>Tray or second launch: the dashboard grows out of where the island rests.</summary>
    private void OpenFromHome() => OpenFromIsland(EnsureIsland().HomePill());

    private static Color BackgroundOf(Window window) => (window.Background as SolidColorBrush)?.Color ?? Colors.Black;

    /// <summary>
    /// Minimise or close-to-tray: the dashboard pours back into the island's notch. The real window
    /// goes away at once (without Windows' own animation) and a stand-in shrinks into the pill.
    /// </summary>
    private void CollapseToIsland(bool minimize)
    {
        var window = _window;
        if (window is null || !window.IsVisible || window.WindowState == WindowState.Minimized)
        {
            if (window is not null && minimize) window.WindowState = WindowState.Minimized;
            else window?.Hide();
            return;
        }
        var from = window.WindowState == WindowState.Maximized
            ? SystemParameters.WorkArea
            : new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight);
        var shot = Island.MorphWindow.Snapshot(window, from.Size);
        var background = BackgroundOf(window);

        SetTransitions(window, enabled: false);
        if (minimize) window.WindowState = WindowState.Minimized;
        else window.Hide();
        var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        restore.Tick += (_, _) => { restore.Stop(); SetTransitions(window, enabled: true); };
        restore.Start();

        var island = EnsureIsland();
        island.Suppress(0.5);
        Island.MorphWindow.PlayBack(from, island.HomePill(), shot, background, null, Services.ThemeService.ReduceMotion);
    }

    /// <summary>Keeps the island out of the way while the dashboard is the thing in front.</summary>
    private void TrackDashboard()
    {
        if (_window is null || _viewModel is null) return;
        _viewModel.Island.DashboardActive = _window.IsVisible && _window.IsActive && _window.WindowState != WindowState.Minimized;
        _viewModel.DashboardVisible = _window.IsVisible && _window.WindowState != WindowState.Minimized;
    }

    /// <summary>
    /// Test hook (--snapshot-ui &lt;folder&gt; --data &lt;folder&gt; [--theme light|dark]): renders each dashboard
    /// page offscreen to PNG and exits. The engine is constructed but never started, so nothing is
    /// captured, ducked or registered, and no window is shown.
    /// </summary>
    private async void SnapshotPages(string[] args, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            int dataArg = Array.FindIndex(args, a => a.Equals("--data", StringComparison.OrdinalIgnoreCase));
            _store = dataArg >= 0 && dataArg + 1 < args.Length ? new SettingsStore(args[dataArg + 1]) : new SettingsStore(Path.Combine(folder, "data"));
            _settings = _store.Load();
            int themeArg = Array.FindIndex(args, a => a.Equals("--theme", StringComparison.OrdinalIgnoreCase));
            string theme = themeArg >= 0 && themeArg + 1 < args.Length ? args[themeArg + 1] : "dark";
            ThemeService.Initialize(theme);
            Controls.SkyBand.Synchronous = true;
            _viewModel = new MainViewModel(new AdaptiveAudioEngine(Path.Combine(folder, "engine")), _store, _settings, (_, _) => true);
            bool demo = args.Contains("--demo-music", StringComparer.OrdinalIgnoreCase);
            if (demo) _viewModel.NowPlaying.StartDemo();
            var window = new MainWindow(_viewModel);
            _viewModel.DashboardVisible = true;
            if (demo) _viewModel.ShowDemoMoment();
            // A throwaway frame first: the switches' animations only start once something renders.
            Island.MorphWindow.Snapshot(window, new Size(1080, 720));
            await Task.Delay(700);
            foreach (var page in new[] { "Home", "Games", "Presets", "Music", "Settings" })
            {
                _viewModel.Page = page;
                await Task.Delay(700); // bindings, icons and first frames settle
                if (Island.MorphWindow.Snapshot(window, new Size(1080, 720)) is System.Windows.Media.Imaging.BitmapSource shot)
                {
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
                    using var file = File.Create(Path.Combine(folder, $"page-{page}-{theme}.png"));
                    encoder.Save(file);
                }
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(folder, "snapshot-error.txt"), ex.ToString());
        }
        Shutdown();
    }

    private static void SetTransitions(Window window, bool enabled)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        int disabled = enabled ? 0 : 1;
        DwmSetWindowAttribute(hwnd, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disabled, sizeof(int));
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void EnsureMainWindow()
    {
        if (_window is not null) return;
        _window = new MainWindow(_viewModel);
        _window.MinimizeRequested += (_, _) => CollapseToIsland(minimize: true);
        _window.Activated += (_, _) => TrackDashboard();
        _window.Deactivated += (_, _) => TrackDashboard();
        _window.StateChanged += (_, _) => TrackDashboard();
        _window.IsVisibleChanged += (_, _) => TrackDashboard();
        _window.Closing += (_, args) =>
        {
            if (Volatile.Read(ref _shuttingDown) == 1 || !_settings.MinimizeToTrayOnClose) return;
            args.Cancel = true;
            CollapseToIsland(minimize: false);
            if (!_shownTrayHint)
            {
                _shownTrayHint = true;
                _tray?.ShowBalloon("Ebb is still listening", "It keeps managing your music from the tray. Right-click the icon to quit.");
            }
        };
        _window.Closed += (_, _) =>
        {
            _window = null;
            if (_viewModel is not null)
            {
                _viewModel.Island.DashboardActive = false;
                _viewModel.DashboardVisible = false;
            }
            if (!_settings.MinimizeToTrayOnClose) Quit();
        };
    }

    public void ShowMainWindow()
    {
        EnsureMainWindow();
        var window = _window!;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void UpdateTray()
    {
        if (_tray is null || _engine is null) return;
        var status = _engine.Status;
        string text = status.State switch
        {
            EngineState.Listening when status.Mode == EngineMode.Game => $"Game mode · {status.GameName}",
            EngineState.Listening => $"{status.GameName} has priority",
            EngineState.WaitingForGame when status.CallName is not null => $"{status.CallName} has priority",
            EngineState.WaitingForGame => "Standing by",
            EngineState.Disabled => "Paused",
            EngineState.Unsupported => "Needs Windows 11",
            EngineState.Error => "Needs attention",
            _ => "Starting",
        };
        _tray.Update(_settings.Enabled, text, _settings.ToggleHotkey, _engine.IsClutch, _settings.ClutchHotkey,
            _viewModel.Presets.Select(p => (p.Id, p.Name)).ToList(), _engine.ActivePreset.Id, _viewModel.PresetContext);
    }

    public void Quit()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1) return;
        _viewModel?.SaveNow();
        _window?.Close();
        _island?.Close();
        _viewModel?.NowPlaying.Dispose();
        _hotkey?.Dispose();
        _tray?.Dispose();
        _engine?.Dispose(); // puts every music app back at the user's volume
        _showEvent?.Set();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _engine?.Dispose();
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void HookCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            args.Handled = true; // keep running; a UI glitch shouldn't stop the music being managed
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log(args.ExceptionObject as Exception);
            try { _engine?.Dispose(); } catch { } // restore volumes before the process goes
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log(args.Exception);
            args.SetObserved();
        };
    }

    private static void Log(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            Directory.CreateDirectory(SettingsStore.DefaultDirectory);
            File.AppendAllText(Path.Combine(SettingsStore.DefaultDirectory, "earshot.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
