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
    private SettingsStore _store = null!;
    private AppSettings _settings = null!;
    private AdaptiveAudioEngine? _engine;
    private MainViewModel _viewModel = null!;
    private TrayIcon? _tray;
    private HotkeyService? _hotkey;
    private MainWindow? _window;
    private IndicatorWindow? _indicator;
    private bool _shownTrayHint;
    private int _shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // One Earshot at a time: a second launch just brings the first one forward.
        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }

        base.OnStartup(e);
        HookCrashHandlers();

        _store = new SettingsStore();
        _settings = _store.Load();

        _engine = new AdaptiveAudioEngine(_store.Directory);
        _engine.Start(_settings);

        _hotkey = new HotkeyService();
        _hotkey.Pressed += (_, _) => _viewModel.ToggleEnabledCommand.Execute(null);
        _hotkey.Register(_settings.ToggleHotkey);

        _viewModel = new MainViewModel(_engine, _store, _settings, gesture => _hotkey.Register(gesture));

        _tray = new TrayIcon(_settings.ToggleHotkey);
        _tray.OpenRequested += (_, _) => ShowMainWindow();
        _tray.ToggleRequested += (_, _) => _viewModel.ToggleEnabledCommand.Execute(null);
        _tray.PreviewRequested += (_, _) => _engine.PreviewDuck();
        _tray.QuitRequested += (_, _) => Quit();
        _engine.StatusChanged += (_, _) => Dispatcher.BeginInvoke(UpdateTray);
        _viewModel.EnabledChanged += (_, _) => UpdateTray();
        UpdateTray();

        _indicator = new IndicatorWindow(_viewModel);
        _viewModel.IndicatorChanged += (_, _) => UpdateIndicator();
        UpdateIndicator();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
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
        if (pageArg >= 0 && pageArg + 1 < e.Args.Length) _viewModel.Page = e.Args[pageArg + 1];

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
        _tray.Update(_settings.Enabled, text, _settings.ToggleHotkey);
    }

    private void UpdateIndicator()
    {
        if (_indicator is null) return;
        if (_viewModel.IsIndicatorVisible) _indicator.ShowIndicator();
        else _indicator.HideIndicator();
    }

    public void Quit()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1) return;
        _viewModel?.SaveNow();
        _window?.Close();
        _indicator?.Close();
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
