using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Earshot.App.Island;
using Earshot.App.Services;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;
using Earshot.Core.Music;
using Earshot.Core.Settings;

namespace Earshot.App.ViewModels;

public enum PickerMode
{
    None,
    MusicApp,
    Game,
}

public sealed partial class MainViewModel : ObservableObject
{
    private const int RecentCueCount = 6;

    private readonly AdaptiveAudioEngine _engine;
    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly Func<string, string, bool> _applyHotkey;
    private double _lastCueTime = double.NegativeInfinity;
    private double _lastSlow, _lastProbe;
    private bool _probing;
    private string? _suggestionCandidate;
    private EngineStatus _status;

    public MainViewModel(AdaptiveAudioEngine engine, SettingsStore store, AppSettings settings, Func<string, string, bool> applyHotkey)
    {
        _engine = engine;
        _store = store;
        _settings = settings;
        _applyHotkey = applyHotkey;
        _status = engine.Status;

        Presets = new ObservableCollection<PresetViewModel>(settings.Presets.Select(p => new PresetViewModel(p, SettingsChanged)));
        Games = new ObservableCollection<GameViewModel>(settings.Games.Select(g => new GameViewModel(g, PresetById(g.PresetId), SettingsChanged)));
        MusicSources = new ObservableCollection<MusicSourceViewModel>(settings.MusicSources.Select(s => new MusicSourceViewModel(s, SettingsChanged)));

        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => o is GameViewModel g && (GameSearch.Length == 0
            || g.Name.Contains(GameSearch, StringComparison.OrdinalIgnoreCase)
            || g.Model.Executables.Any(e => e.Contains(GameSearch, StringComparison.OrdinalIgnoreCase)));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(GameViewModel.IsRunning), ListSortDirection.Descending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(GameViewModel.Name), ListSortDirection.Ascending));

        CueStats = new ObservableCollection<CueStatViewModel>
        {
            new(CueCategory.Footstep, "Steps", Theme.Brush("Footstep")),
            new(CueCategory.Voice, "Voice", Theme.Brush("Voice")),
            new(CueCategory.Utility, "Utility", Theme.Brush("Utility")),
            new(CueCategory.Impact, "Gunfire", Theme.Brush("Impact")),
        };

        _hotkeyText = settings.ToggleHotkey;
        _clutchHotkeyText = settings.ClutchHotkey;

        NowPlaying = new NowPlayingService();
        NowPlaying.Changed += (_, _) => _engine.SetPlayingMediaSource(NowPlaying.IsPlaying ? NowPlaying.SourceProcessName : null);
        NowPlaying.Start(() => _settings.MusicSources.Where(s => s.Enabled).Select(s => s.ProcessName).ToList());
        Island = new IslandController(engine, NowPlaying)
        {
            Hotkey = settings.ToggleHotkey,
            ClutchHotkey = settings.ClutchHotkey,
            ShowNowPlaying = settings.IslandNowPlaying,
            ShowInGames = settings.IslandInGames,
            GameCount = settings.Games.Count(g => g.Enabled),
        };
        _isWindowsDuckingOn = WindowsDucking.IsActive;
        _showWelcome = !settings.HasSeenWelcome;
        Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.1.0";

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => SaveNow();

        _liveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _liveTimer.Tick += (_, _) => LiveTick();
        _liveTimer.Start();
        InitNow();

        engine.StatusChanged += (_, status) => Application.Current?.Dispatcher.BeginInvoke(() => ApplyStatus(status));
        // The hidden live tick parks at rest; anything that could need it starts it again.
        engine.ForegroundChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(WakeLive);
        Island.Changed += (_, _) => WakeLive();
        NowPlaying.Changed += (_, _) => WakeLive();
        engine.RunningGamesChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(ApplyRunningGames);
        engine.SessionEnded += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() => UpdateSession());
        RefreshUsage();
        ApplyStatus(engine.Status);
        ApplyRunningGames();
    }

    public AdaptiveAudioEngine Engine => _engine;
    public ObservableCollection<PresetViewModel> Presets { get; }
    public ObservableCollection<GameViewModel> Games { get; }
    public ICollectionView GamesView { get; }
    public ObservableCollection<MusicSourceViewModel> MusicSources { get; }
    public ObservableCollection<CueStatViewModel> CueStats { get; }
    public ObservableCollection<RecentCueViewModel> RecentCues { get; } = new();
    public ObservableCollection<PickerItem> PickerItems { get; } = new();
    public string Version { get; }
    public IslandController Island { get; }
    public NowPlayingService NowPlaying { get; }

    public event EventHandler? EnabledChanged;

    /// <summary>Island position or mode changed; the floating window needs reconfiguring.</summary>
    public event EventHandler? IslandSettingsChanged;

    // ================================================================== navigation

    [ObservableProperty] private string _page = "Home";

    [RelayCommand]
    private void Navigate(string page)
    {
        EditingPreset = null;
        Picker = PickerMode.None;
        Page = page;
    }

    // ================================================================== status

    [ObservableProperty] private string _greeting = "";
    [ObservableProperty] private string _title = "Starting up";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _statusKey = "waiting";
    [ObservableProperty] private string _statusShort = "Starting";
    [ObservableProperty] private string _statusLine = "";
    [ObservableProperty] private string _activePresetName = "";
    [ObservableProperty] private string _activeGameName = "";
    [ObservableProperty] private bool _hasGame;

    private void ApplyStatus(EngineStatus status)
    {
        _status = status;
        bool listening = status.State == EngineState.Listening;
        bool inGame = listening && status.Mode == EngineMode.Game;
        HasGame = inGame;
        ActiveGameName = status.GameName ?? "";
        ActivePresetName = status.PresetName;

        int hour = DateTime.Now.Hour;
        Greeting = hour < 5 ? "Late night session" : hour < 12 ? "Good morning" : hour < 18 ? "Good afternoon" : "Good evening";

        (StatusKey, StatusShort) = status.State switch
        {
            EngineState.Listening => ("live", inGame ? "Game mode" : "Focus"),
            EngineState.WaitingForGame => ("waiting", status.CallName is not null ? "On a call" : "Standing by"),
            EngineState.Disabled => ("paused", "Paused"),
            EngineState.Unsupported => ("error", "Not supported"),
            EngineState.Error => ("error", "Needs attention"),
            _ => ("waiting", "Starting"),
        };

        StatusLine = inGame ? $"{status.GameName} · {status.PresetName}" : listening ? status.GameName ?? "" : status.CallName ?? "";
        if (_engine.IsClutch) (StatusKey, StatusShort) = ("error", "Clutch on");

        Title = status.State switch
        {
            EngineState.Listening when inGame => $"Playing {status.GameName}",
            EngineState.Listening => $"{status.GameName} has priority",
            EngineState.WaitingForGame when status.CallName is not null => $"{status.CallName} has priority",
            EngineState.WaitingForGame => "Standing by",
            EngineState.Disabled => "Ducking is paused",
            EngineState.Unsupported => "This PC can't listen yet",
            EngineState.Error => "Something needs attention",
            _ => "Starting up",
        };

        int ready = Games.Count(g => g.Enabled);
        Subtitle = status.State switch
        {
            EngineState.Listening when inGame => "Footsteps, callouts and shots come first. The music drifts back after.",
            EngineState.Listening => "When it speaks or plays, your music steps aside, then drifts back.",
            EngineState.WaitingForGame => "Click into a video, a call or a game and it gets priority over your music.",
            EngineState.Disabled => $"Your music plays at your volume, untouched. Press {_settings.ToggleHotkey} to resume.",
            _ => status.Message ?? "",
        };

        RefreshActive();
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(CurrentPreset));
        OnPropertyChanged(nameof(PresetContext));
        Island.GameCount = ready;
        Island.Update(status, _settings.Enabled, _engine.IsClutch);
        UpdateSession();
    }

    /// <summary>Marks the preset and game Ebb is using right now.</summary>
    private void RefreshActive()
    {
        var presetId = _engine.ActivePreset.Id;
        foreach (var p in Presets) p.IsActive = p.Id == presetId;
        var gameId = _engine.CurrentGame?.Id;
        foreach (var g in Games) g.IsActive = g.Id == gameId;
    }

    // ================================================================== live numbers

    [ObservableProperty] private string _musicVolumeText = "100%";
    [ObservableProperty] private string _duckText = "Full volume";
    [ObservableProperty] private double _musicGain = 1;
    [ObservableProperty] private string _musicAppsText = "None playing";
    [ObservableProperty] private string _musicAppsDetail = "Play something in Spotify or another music app.";
    [ObservableProperty] private int _musicAppCount;
    [ObservableProperty] private bool _hasRecentCues;
    [ObservableProperty] private bool _isRecording;

    private bool _dashboardVisible;
    private double _lastLiveTime = double.NaN;

    /// <summary>
    /// Whether the dashboard is on screen. While it isn't, the live tick skips everything that only
    /// feeds the window and slows down, keeping only cues, stats and the island fed.
    /// </summary>
    public bool DashboardVisible
    {
        get => _dashboardVisible;
        set
        {
            if (_dashboardVisible == value) return;
            _dashboardVisible = value;
            if (value)
            {
                SlowTick(_engine.Now); // catch the rows up straight away
                SetLiveInterval(50);
                WakeLive();
            }
        }
    }

    private void SetLiveInterval(int ms)
    {
        var interval = TimeSpan.FromMilliseconds(ms);
        if (_liveTimer.Interval != interval) _liveTimer.Interval = interval;
    }

    private void WakeLive()
    {
        if (!_liveTimer.IsEnabled) _liveTimer.Start();
    }

    private void LiveTick()
    {
        double now = _engine.Now;
        double dt = double.IsNaN(_lastLiveTime) ? 0.05 : Math.Clamp(now - _lastLiveTime, 0, 1);
        _lastLiveTime = now;
        double duck = _engine.CurrentDuckDb;
        if (duck > 0.75) _loweredSeconds += dt;
        bool park = false;
        if (_dashboardVisible)
        {
            double gain = Math.Pow(10, -duck / 20);
            MusicGain = gain;
            MusicVolumeText = $"{gain * 100:0}%";
            DuckText = duck < 0.3 ? "Full volume" : $"Lowered {duck:0} dB";
            NowLive(duck);
        }
        else
        {
            // Hidden: 10 Hz while ducking or listening (the island reacts to it), 4 Hz at rest; playback changes arrive as events.
            bool busy = duck > 0.05 || Island.Clutch || _status.State == EngineState.Listening;
            SetLiveInterval(busy ? 100 : 250);
            // Nothing can change without an event waking us: stop ticking altogether (a timer alone costs ~1-2 ms/s).
            park = !busy && _status.CallName is null && !(Island.Announcement?.Until > Motion.FrameTicker.Now)
                && Suggestion is null && !GameSuggester.ForegroundIsFullScreen();
        }

        foreach (var cue in _engine.GetCues(_lastCueTime))
        {
            _lastCueTime = cue.Time;
            CueStats.First(s => s.Category == cue.Category).Count++;
            Island.PushCue(cue);

            // Voice is reported several times a second while someone talks: fold repeats together.
            if (RecentCues.Count > 0 && RecentCues[0].Category == cue.Category && cue.Time - RecentCues[0].Time < 1.5
                && RecentCues[0].Mattered == cue.Importance >= 0.02)
                continue;

            var preset = _engine.ActivePreset;
            double depth = preset.Ducking.MaxDuckDb * _settings.DuckStrength * cue.Importance;
            RecentCues.Insert(0, new RecentCueViewModel(cue.Category, cue.Time, cue.Importance, depth));
            if (cue.Importance >= 0.02) CountMoment();
            while (RecentCues.Count > RecentCueCount) RecentCues.RemoveAt(RecentCues.Count - 1);
        }
        HasRecentCues = RecentCues.Count > 0;
        Island.Poll();

        // Slow work runs on wall time, whatever the tick rate.
        if (now - _lastSlow >= 1) { _lastSlow = now; SlowTick(now); }
        if (now - _lastProbe >= 3) { _lastProbe = now; ProbeForGames(); }
        if (park) { _liveTimer.Stop(); _lastLiveTime = double.NaN; }
    }

    private void SlowTick(double now)
    {
        if (_dashboardVisible) foreach (var cue in RecentCues) cue.UpdateAgo(now);
        if (_status is { State: EngineState.Listening, Mode: EngineMode.Game }) UpdateSession();

        var sessions = _engine.MusicSessions;
        foreach (var source in MusicSources)
        {
            var match = sessions.Where(s => s.ProcessName.Equals(source.ProcessName, StringComparison.OrdinalIgnoreCase)).ToList();
            source.IsActive = match.Count > 0;
            source.Baseline = match.Count > 0 ? match.Max(m => m.BaselineVolume) : 0;
            source.Current = match.Count > 0 ? match.Max(m => m.CurrentVolume) : 0;
        }

        var names = MusicSources.Where(s => s.IsActive).Select(s => s.Name).ToList();
        MusicAppCount = names.Count;
        MusicAppsText = names.Count switch { 0 => "None found", 1 => names[0], _ => $"{names.Count} apps" };
        MusicAppsDetail = names.Count switch
        {
            0 => "Open Spotify or another music app.",
            1 => "Ebb manages its volume.",
            _ => string.Join(", ", names),
        };
        NowSlow();
    }

    private void ApplyRunningGames()
    {
        var running = _engine.RunningGameIds;
        bool changed = false;
        foreach (var g in Games)
        {
            bool now = running.Contains(g.Id);
            if (g.IsRunning == now) continue;
            g.IsRunning = now;
            changed = true;
        }
        if (changed) GamesView.Refresh();
    }

    // ================================================================== session stats

    [ObservableProperty] private bool _hasSession;
    [ObservableProperty] private string _sessionLabel = "This session";
    [ObservableProperty] private string _sessionGame = "";
    [ObservableProperty] private string _sessionDuration = "";
    [ObservableProperty] private string _sessionCues = "";
    [ObservableProperty] private string _sessionCuesDetail = "";
    [ObservableProperty] private string _sessionLowered = "";
    [ObservableProperty] private string _sessionLoweredDetail = "";
    [ObservableProperty] private double _sessionLoweredFraction;
    [ObservableProperty] private string _sessionDeepest = "";

    private void UpdateSession()
    {
        var current = _engine.CurrentSession;
        var stats = current ?? _engine.LastSession;
        HasSession = stats is not null;
        if (stats is null) return;

        SessionLabel = current is not null ? "This session" : $"Last session · {stats.StartedAt:ddd HH:mm}";
        SessionGame = stats.GameName;
        var d = stats.Duration;
        SessionDuration = d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes:00}m" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}m {d.Seconds:00}s" : $"{d.Seconds}s";
        SessionCues = stats.Cues.ToString("N0");
        SessionCuesDetail = stats.Cues == 0 ? "No sounds yet" : $"{stats.CuesActedOn:N0} moved the music";
        SessionLowered = $"{stats.LoweredFraction:P0}";
        SessionLoweredDetail = $"{TimeSpan.FromSeconds(stats.SecondsLowered):m\\:ss} with music lowered";
        SessionLoweredFraction = stats.LoweredFraction;
        SessionDeepest = stats.DeepestDb < 0.5 ? "Never lowered" : $"Deepest dip \u2212{stats.DeepestDb:0} dB";
    }

    // ================================================================== game suggestions

    [ObservableProperty] private GameSuggestion? _suggestion;
    public bool HasSuggestion => Suggestion is not null;
    partial void OnSuggestionChanged(GameSuggestion? value) => OnPropertyChanged(nameof(HasSuggestion));

    /// <summary>Looks for a full-screen game that isn't in the library (twice in a row, to avoid noise).</summary>
    private async void ProbeForGames()
    {
        if (_probing || Suggestion is not null || _status is { State: EngineState.Listening, Mode: EngineMode.Game }) return;
        if (!GameSuggester.ForegroundIsFullScreen()) { _suggestionCandidate = null; return; }
        _probing = true;
        try
        {
            var known = _settings.Games.SelectMany(g => g.Executables).Concat(_settings.MusicSources.Select(s => s.ProcessName)).ToList();
            var ignored = _settings.IgnoredSuggestions.ToList();
            var found = await Task.Run(() => GameSuggester.Probe(known, ignored));
            if (found is null)
            {
                _suggestionCandidate = null;
            }
            else if (_suggestionCandidate == found.ProcessName)
            {
                Suggestion = found;
                Island.Announce($"Playing {found.DisplayName}?", "Open Ebb to listen to it too", Icons.Lucide.Gamepad2, IslandController.Blue, 3.2);
            }
            else
            {
                _suggestionCandidate = found.ProcessName;
            }
        }
        finally
        {
            _probing = false;
        }
    }

    [RelayCommand]
    private void AddSuggestion()
    {
        if (Suggestion is not { } s) return;
        var model = new GameEntry { Name = s.DisplayName, Executables = new List<string> { s.ProcessName }, PresetId = _settings.DefaultPresetId };
        _settings.Games.Insert(0, model);
        Games.Insert(0, new GameViewModel(model, PresetById(model.PresetId), SettingsChanged));
        Suggestion = null;
        SettingsChanged();
    }

    [RelayCommand]
    private void DismissSuggestion()
    {
        if (Suggestion is not { } s) return;
        _settings.IgnoredSuggestions.Add(s.ProcessName);
        Suggestion = null;
        SettingsChanged();
    }

    // ================================================================== master switch, clutch, island

    public bool IsEnabled
    {
        get => _settings.Enabled;
        set
        {
            if (_settings.Enabled == value) return;
            _settings.Enabled = value;
            OnPropertyChanged();
            SettingsChanged();
            Island.Update(_status, value, _engine.IsClutch);
            EnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void ToggleEnabled() => IsEnabled = !IsEnabled;

    public bool IsClutch => _engine.IsClutch;

    /// <summary>Holds the music right down until toggled again, whatever the game is doing.</summary>
    [RelayCommand]
    private void ToggleClutch()
    {
        _engine.SetClutch(!_engine.IsClutch);
        OnPropertyChanged(nameof(IsClutch));
        if (_status is not null)
        {
            ApplyStatus(_status);
            Island.Update(_status, _settings.Enabled, _engine.IsClutch);
        }
        EnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    public string IslandMode
    {
        get => _settings.IslandMode;
        set
        {
            if (value is null || _settings.IslandMode == value) return;
            _settings.IslandMode = value;
            OnPropertyChanged();
            SettingsChanged();
            IslandSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string IslandPosition
    {
        get => _settings.IslandPosition;
        set
        {
            if (value is null || _settings.IslandPosition == value) return;
            _settings.IslandPosition = value;
            OnPropertyChanged();
            SettingsChanged();
            IslandSettingsChanged?.Invoke(this, EventArgs.Empty);
            Island.Announce("Island moved", value switch { "top" => "It now hangs from the top of your screen", "bottom" => "It now sits on the taskbar edge", "left" => "It now hangs from the left edge", "right" => "It now hangs from the right edge", _ => "It stays where you put it" }, Icons.Lucide.Monitor, IslandController.White, 2);
        }
    }

    /// <summary>The user dragged the island somewhere: remember it (without re-placing it or announcing).</summary>
    public void SetIslandPlacement(string dock, double x, double y)
    {
        _settings.IslandX = Math.Round(x, 1);
        _settings.IslandY = Math.Round(y, 1);
        if (_settings.IslandPosition != dock)
        {
            _settings.IslandPosition = dock;
            OnPropertyChanged(nameof(IslandPosition));
        }
        SettingsChanged();
    }

    public Point? IslandAnchor => _settings.IslandX is { } x && _settings.IslandY is { } y ? new Point(x, y) : null;

    public bool IslandNowPlaying
    {
        get => _settings.IslandNowPlaying;
        set
        {
            if (_settings.IslandNowPlaying == value) return;
            _settings.IslandNowPlaying = value;
            Island.ShowNowPlaying = value;
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    public bool IslandInGames
    {
        get => _settings.IslandInGames;
        set
        {
            if (_settings.IslandInGames == value) return;
            _settings.IslandInGames = value;
            Island.ShowInGames = value;
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    /// <summary>Shows a sample notification on the floating island so the user can see where it is.</summary>
    [RelayCommand]
    private void TestIsland() =>
        Island.Announce("This is the island", "It shows up while you play or listen to music", Icons.Lucide.Sparkles, IslandController.White, 3);

    public string ThemeMode
    {
        get => _settings.Theme;
        set
        {
            if (value is null || _settings.Theme == value) return;
            _settings.Theme = value;
            ThemeService.SetMode(value);
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    // ================================================================== Windows' own ducking

    [ObservableProperty] private bool _isWindowsDuckingOn;
    public string WindowsDuckingText => $"During calls Windows {WindowsDucking.Describe()}, your game included. That fights Ebb.";

    [RelayCommand]
    private void FixWindowsDucking()
    {
        WindowsDucking.Disable();
        IsWindowsDuckingOn = WindowsDucking.IsActive;
        if (!IsWindowsDuckingOn) Island.Announce("Fixed", "Windows no longer turns your game down during calls", Icons.Lucide.Check, IslandController.Green, 2.4);
    }

    // ================================================================== welcome

    [ObservableProperty] private bool _showWelcome;

    [RelayCommand]
    private void DismissWelcome()
    {
        ShowWelcome = false;
        _settings.HasSeenWelcome = true;
        SettingsChanged();
    }

    // ================================================================== presets

    /// <summary>The preset in use right now; setting it changes the preset of whatever is playing.</summary>
    public PresetViewModel CurrentPreset
    {
        get => PresetById(_engine.ActivePreset.Id);
        set
        {
            if (value is null) return;
            if (_settings.ForcePresetId is not null)
            {
                ForcedPreset = value;
            }
            else if (_engine.CurrentGame is { } game && Games.FirstOrDefault(g => g.Id == game.Id) is { } vm)
            {
                vm.Preset = value;
            }
            else
            {
                DefaultPreset = value;
            }
            OnPropertyChanged();
        }
    }

    /// <summary>Explains what changing <see cref="CurrentPreset"/> affects.</summary>
    public string PresetContext =>
        _settings.ForcePresetId is not null ? "Used for every game"
        : _engine.CurrentGame is { } game ? $"Set for {game.Name}"
        : "Default for games";

    public PresetViewModel DefaultPreset
    {
        get => PresetById(_settings.DefaultPresetId);
        set
        {
            if (value is null || _settings.DefaultPresetId == value.Id) return;
            _settings.DefaultPresetId = value.Id;
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    public bool UseOnePreset
    {
        get => _settings.ForcePresetId is not null;
        set
        {
            if (UseOnePreset == value) return;
            _settings.ForcePresetId = value ? _settings.DefaultPresetId : null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ForcedPreset));
            SettingsChanged();
        }
    }

    public PresetViewModel ForcedPreset
    {
        get => PresetById(_settings.ForcePresetId ?? _settings.DefaultPresetId);
        set
        {
            if (value is null || _settings.ForcePresetId == value.Id) return;
            _settings.ForcePresetId = value.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UseOnePreset));
            SettingsChanged();
        }
    }

    [ObservableProperty] private PresetViewModel? _editingPreset;
    public bool IsEditorOpen => EditingPreset is not null;
    partial void OnEditingPresetChanged(PresetViewModel? value) => OnPropertyChanged(nameof(IsEditorOpen));

    [RelayCommand]
    private void CustomizePreset(PresetViewModel? preset) => EditingPreset = preset ?? CurrentPreset;

    [RelayCommand]
    private void CloseEditor() => EditingPreset = null;

    [RelayCommand]
    private void PreviewPreset(PresetViewModel? preset) => _engine.PreviewDuck(preset?.Model);

    [RelayCommand]
    private void NewPreset(PresetViewModel? basedOn)
    {
        var source = (basedOn ?? PresetById(BuiltInPresets.BalancedId)).Model;
        var model = source.Clone();
        model.Id = Guid.NewGuid().ToString("N");
        model.IsBuiltIn = false;
        model.Name = basedOn is null ? "My preset" : $"{source.Name} (mine)";
        model.Description = basedOn is null ? "Your own mix." : $"Based on {source.Name}.";
        _settings.Presets.Add(model);
        var vm = new PresetViewModel(model, SettingsChanged);
        Presets.Add(vm);
        EditingPreset = vm;
        SettingsChanged();
    }

    [RelayCommand]
    private void ResetPreset(PresetViewModel? preset) => (preset ?? EditingPreset)?.ResetToDefault();

    [RelayCommand]
    private void DeletePreset(PresetViewModel? preset)
    {
        preset ??= EditingPreset;
        if (preset is null || preset.IsBuiltIn) return;

        var fallback = PresetById(BuiltInPresets.BalancedId);
        if (_settings.DefaultPresetId == preset.Id) _settings.DefaultPresetId = fallback.Id;
        if (_settings.ForcePresetId == preset.Id) _settings.ForcePresetId = null;
        foreach (var g in Games.Where(g => g.Preset == preset)) g.SetPresetSilently(DefaultPreset);

        _settings.Presets.Remove(preset.Model);
        Presets.Remove(preset);
        if (EditingPreset == preset) EditingPreset = null;
        OnPropertyChanged(nameof(DefaultPreset));
        OnPropertyChanged(nameof(ForcedPreset));
        OnPropertyChanged(nameof(UseOnePreset));
        SettingsChanged();
    }

    private void RefreshUsage()
    {
        foreach (var p in Presets) p.UsedBy = Games.Count(g => g.Preset == p);
    }

    private PresetViewModel PresetById(string? id) =>
        Presets.FirstOrDefault(p => p.Id == id)
        ?? Presets.FirstOrDefault(p => p.Id == BuiltInPresets.BalancedId)
        ?? Presets.First();

    // ================================================================== games

    [ObservableProperty] private string _gameSearch = "";
    partial void OnGameSearchChanged(string value) => GamesView.Refresh();

    [RelayCommand]
    private void RemoveGame(GameViewModel game)
    {
        if (!game.IsCustom) return;
        _settings.Games.Remove(game.Model);
        Games.Remove(game);
        SettingsChanged();
    }

    // ================================================================== picker (add game / music app)

    [ObservableProperty] private PickerMode _picker = PickerMode.None;
    [ObservableProperty] private string _customProcessName = "";
    [ObservableProperty] private bool _isScanning;

    public bool IsPickerOpen => Picker != PickerMode.None;
    public string PickerTitle => Picker == PickerMode.Game ? "Add a game" : "Add a music app";
    public string PickerSubtitle => Picker == PickerMode.Game
        ? "Start the game, then pick it below. Apps that are making sound are listed first."
        : "Start your player and play something, then pick it below.";

    partial void OnPickerChanged(PickerMode value)
    {
        OnPropertyChanged(nameof(IsPickerOpen));
        OnPropertyChanged(nameof(PickerTitle));
        OnPropertyChanged(nameof(PickerSubtitle));
    }

    [RelayCommand]
    private async Task OpenPicker(string mode)
    {
        Picker = mode == "game" ? PickerMode.Game : PickerMode.MusicApp;
        CustomProcessName = "";
        PickerItems.Clear();
        IsScanning = true;
        try
        {
            var apps = await Task.Run(AudioSessionScanner.GetAudioApps);
            foreach (var app in apps.OrderByDescending(a => a.IsPlaying))
                PickerItems.Add(new PickerItem(app.ProcessName, app.DisplayName, app.IsPlaying));
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private void ClosePicker() => Picker = PickerMode.None;

    [RelayCommand]
    private void Pick(PickerItem item) => AddProcess(item.ProcessName, item.DisplayName);

    [RelayCommand]
    private void PickCustom()
    {
        var name = CustomProcessName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length > 0) AddProcess(name, name);
    }

    private void AddProcess(string processName, string displayName)
    {
        if (Picker == PickerMode.Game)
        {
            var existing = Games.FirstOrDefault(g => g.Model.Matches(processName));
            if (existing is not null)
            {
                existing.Enabled = true;
            }
            else
            {
                var model = new GameEntry
                {
                    Name = displayName,
                    Executables = new List<string> { processName },
                    PresetId = _settings.DefaultPresetId,
                };
                _settings.Games.Insert(0, model);
                Games.Insert(0, new GameViewModel(model, PresetById(model.PresetId), SettingsChanged));
                SettingsChanged();
            }
            GameSearch = "";
        }
        else
        {
            var existing = MusicSources.FirstOrDefault(s => s.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Enabled = true;
            }
            else
            {
                var model = new MusicSource { Name = displayName, ProcessName = processName, Enabled = true };
                _settings.MusicSources.Insert(0, model);
                MusicSources.Insert(0, new MusicSourceViewModel(model, SettingsChanged));
                SettingsChanged();
            }
        }
        Picker = PickerMode.None;
    }

    [RelayCommand]
    private void RemoveMusicSource(MusicSourceViewModel source)
    {
        _settings.MusicSources.Remove(source.Model);
        MusicSources.Remove(source);
        SettingsChanged();
    }

    // ================================================================== app settings

    public double Sensitivity
    {
        get => _settings.Sensitivity;
        set { if (Math.Abs(_settings.Sensitivity - value) < 1e-9) return; _settings.Sensitivity = value; OnPropertyChanged(); SettingsChanged(); }
    }

    public double DuckStrength
    {
        get => _settings.DuckStrength;
        set { if (Math.Abs(_settings.DuckStrength - value) < 1e-9) return; _settings.DuckStrength = value; OnPropertyChanged(); SettingsChanged(); }
    }

    public bool LaunchAtStartup
    {
        get => _settings.LaunchAtStartup;
        set
        {
            if (_settings.LaunchAtStartup == value) return;
            _settings.LaunchAtStartup = value;
            StartupService.SetEnabled(value);
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    public bool StartMinimized
    {
        get => _settings.StartMinimized;
        set { if (_settings.StartMinimized == value) return; _settings.StartMinimized = value; OnPropertyChanged(); SettingsChanged(); }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _settings.MinimizeToTrayOnClose;
        set { if (_settings.MinimizeToTrayOnClose == value) return; _settings.MinimizeToTrayOnClose = value; OnPropertyChanged(); SettingsChanged(); }
    }

    [ObservableProperty] private string _hotkeyText;
    [ObservableProperty] private string _hotkeyMessage = "";
    public string Hotkey => _settings.ToggleHotkey;

    [RelayCommand]
    private void ApplyHotkey()
    {
        if (_applyHotkey("toggle", HotkeyText))
        {
            _settings.ToggleHotkey = HotkeyText;
            Island.Hotkey = HotkeyText;
            HotkeyMessage = $"{HotkeyText} now pauses and resumes Ebb.";
            OnPropertyChanged(nameof(Hotkey));
            SettingsChanged();
        }
        else
        {
            HotkeyMessage = "That shortcut is taken or not valid. Try something like Ctrl+Alt+M.";
        }
    }

    [ObservableProperty] private string _clutchHotkeyText;
    [ObservableProperty] private string _clutchHotkeyMessage = "";
    public string ClutchHotkey => _settings.ClutchHotkey;

    [RelayCommand]
    private void ApplyClutchHotkey()
    {
        if (_applyHotkey("clutch", ClutchHotkeyText))
        {
            _settings.ClutchHotkey = ClutchHotkeyText;
            Island.ClutchHotkey = ClutchHotkeyText;
            ClutchHotkeyMessage = $"{ClutchHotkeyText} now holds your music down until you press it again.";
            OnPropertyChanged(nameof(ClutchHotkey));
            SettingsChanged();
        }
        else
        {
            ClutchHotkeyMessage = "That shortcut is taken or not valid. Try something like Ctrl+Alt+N.";
        }
    }

    public double ClutchDepthDb
    {
        get => _settings.ClutchDepthDb;
        set { if (Math.Abs(_settings.ClutchDepthDb - value) < 1e-9) return; _settings.ClutchDepthDb = value; OnPropertyChanged(); SettingsChanged(); }
    }

    [RelayCommand]
    private void ToggleRecording()
    {
        if (_engine.IsRecording)
        {
            _engine.StopRecording();
            IsRecording = false;
            return;
        }

        var path = Path.Combine(_store.Directory, "recordings", $"game-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
        _engine.StartRecording(path);
        IsRecording = true;
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        Directory.CreateDirectory(_store.Directory);
        Process.Start(new ProcessStartInfo(_store.Directory) { UseShellExecute = true });
    }

    // ================================================================== persistence

    private void SettingsChanged()
    {
        _engine.ApplySettings(_settings);
        RefreshUsage();
        RefreshActive();
        OnPropertyChanged(nameof(CurrentPreset));
        OnPropertyChanged(nameof(PresetContext));
        Island.PresetChanged(_engine.ActivePreset.Name);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveNow()
    {
        _saveTimer.Stop();
        try { _store.Save(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}