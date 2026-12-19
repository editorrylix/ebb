using System.IO;
using System.Threading;
using System.Windows;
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
        // One Earshot at a time: a second launch just brings the first one forward. A run against
        // a separate --data folder is its own instance, so demos and tests never disturb the real one.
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
        _tray.OpenRequested += (_, _) => ShowMainWindow();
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

        _island = new IslandWindow(_viewModel.Island);
        _island.Configure(_settings.IslandMode, _settings.IslandPosition);
        _viewModel.IslandSettingsChanged += (_, _) => _island.Configure(_settings.IslandMode, _settings.IslandPosition);

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _showEventName);
        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
            {
                if (Volatile.Read(ref _shuttingDown) == 1) return;
                Dispatcher.BeginInvoke(ShowMainWindow);
            }
        }) { IsBackground = true, Name = "Earshot single-instance listener" };
        listener.Start();

        int pageArg = Array.FindIndex(e.Args, a => a.Equals("--page", StringComparison.OrdinalIgnoreCase));
        if (pageArg >= 0 && pageArg + 1 < e.Args.Length && new[] { "Home", "Games", "Presets", "Music", "Settings" }.FirstOrDefault(p => p.Equals(e.Args[pageArg + 1], StringComparison.OrdinalIgnoreCase)) is { } page)
            _viewModel.Page = page;

        bool minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase) || _settings.StartMinimized;
        if (!minimized) ShowMainWindow();
    }

    public void ShowMainWindow()
    {
        if (_window is null)
        {
            _window = new MainWindow(_viewModel);
            _window.Closing += (_, args) =>
            {
                if (Volatile.Read(ref _shuttingDown) == 1 || !_settings.MinimizeToTrayOnClose) return;
                args.Cancel = true;
                _window.Hide();
                if (!_shownTrayHint)
                {
                    _shownTrayHint = true;
                    _tray?.ShowBalloon("Earshot is still listening", "It keeps managing your music from the tray. Right-click the icon to quit.");
                }
            };
            _window.Closed += (_, _) =>
            {
                _window = null;
                if (!_settings.MinimizeToTrayOnClose) Quit();
            };
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void UpdateTray()
    {
        if (_tray is null || _engine is null) return;
        var status = _engine.Status;
        string text = status.State switch
        {
            EngineState.Listening => $"Listening to {status.GameName} · {status.PresetName}",
            EngineState.WaitingForGame => "Waiting for a game",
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
