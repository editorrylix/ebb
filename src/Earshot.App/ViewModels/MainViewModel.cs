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
    private readonly Func<string, bool> _applyHotkey;
    private double _lastCueTime = double.NegativeInfinity;
    private int _tick;
    private bool _scanningGames;
    private EngineStatus _status;

    public MainViewModel(AdaptiveAudioEngine engine, SettingsStore store, AppSettings settings, Func<string, bool> applyHotkey)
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
        Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.1.0";

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => SaveNow();

        _liveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _liveTimer.Tick += (_, _) => LiveTick();
        _liveTimer.Start();

        engine.StatusChanged += (_, status) => Application.Current?.Dispatcher.BeginInvoke(() => ApplyStatus(status));
        RefreshUsage();
        ApplyStatus(engine.Status);
        ScanGames();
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

    public event EventHandler? EnabledChanged;
    public event EventHandler? IndicatorChanged;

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
        HasGame = status.State == EngineState.Listening;
        ActiveGameName = status.GameName ?? "";
        ActivePresetName = status.PresetName;

        int hour = DateTime.Now.Hour;
        Greeting = hour < 5 ? "Late night session" : hour < 12 ? "Good morning" : hour < 18 ? "Good afternoon" : "Good evening";

        (StatusKey, StatusShort) = status.State switch
        {
            EngineState.Listening => ("live", "Listening"),
            EngineState.WaitingForGame => ("waiting", "Waiting for a game"),
            EngineState.Disabled => ("paused", "Paused"),
            EngineState.Unsupported => ("error", "Not supported"),
            EngineState.Error => ("error", "Needs attention"),
            _ => ("waiting", "Starting"),
        };

        StatusLine = status.State == EngineState.Listening ? $"{status.GameName} · {status.PresetName}" : status.PresetName;

        Title = status.State switch
        {
            EngineState.Listening => $"Listening to {status.GameName}",
            EngineState.WaitingForGame => "Waiting for a game",
            EngineState.Disabled => "Ducking is paused",
            EngineState.Unsupported => "This PC can't listen yet",
            EngineState.Error => "Something needs attention",
            _ => "Starting up",
        };

        int ready = Games.Count(g => g.Enabled);
        Subtitle = status.State switch
        {
            EngineState.Listening => "Your music steps aside when a sound matters, then drifts back.",
            EngineState.WaitingForGame => $"Launch any of your {ready} games and Earshot starts listening on its own.",
            EngineState.Disabled => $"Your music plays at your volume, untouched. Press {_settings.ToggleHotkey} to resume.",
            _ => status.Message ?? "",
        };

        RefreshActive();
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(CurrentPreset));
        OnPropertyChanged(nameof(PresetContext));
        UpdateIndicator();
    }

    /// <summary>Marks the preset and game Earshot is using right now.</summary>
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
    [ObservableProperty] private string _indicatorText = "Listening";
    [ObservableProperty] private bool _isIndicatorDucking;

    private void LiveTick()
    {
        double duck = _engine.CurrentDuckDb;
        double gain = Math.Pow(10, -duck / 20);
        MusicGain = gain;
        MusicVolumeText = $"{gain * 100:0}%";
        DuckText = duck < 0.3 ? "Full volume" : $"Lowered {duck:0} dB";
        IsIndicatorDucking = duck >= 0.5;
        IndicatorText = duck >= 0.5 ? $"Music -{duck:0} dB" : "Listening";

        double now = _engine.Now;
        foreach (var cue in _engine.GetCues(_lastCueTime))
        {
            _lastCueTime = cue.Time;
            CueStats.First(s => s.Category == cue.Category).Count++;

            // Voice is reported several times a second while someone talks: fold repeats together.
            if (RecentCues.Count > 0 && RecentCues[0].Category == cue.Category && cue.Time - RecentCues[0].Time < 1.5
                && RecentCues[0].Mattered == cue.Importance >= 0.02)
                continue;

            var preset = _engine.ActivePreset;
            double depth = preset.Ducking.MaxDuckDb * _settings.DuckStrength * cue.Importance;
            RecentCues.Insert(0, new RecentCueViewModel(cue.Category, cue.Time, cue.Importance, depth));
            while (RecentCues.Count > RecentCueCount) RecentCues.RemoveAt(RecentCues.Count - 1);
        }
        HasRecentCues = RecentCues.Count > 0;

        if (++_tick % 20 == 0) SlowTick(now);
        if (_tick % 60 == 0) ScanGames();
    }

    private void SlowTick(double now)
    {
        foreach (var cue in RecentCues) cue.UpdateAgo(now);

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
            1 => "Earshot manages its volume.",
            _ => string.Join(", ", names),
        };
    }

    private async void ScanGames()
    {
        if (_scanningGames) return;
        _scanningGames = true;
        try
        {
            var snapshot = _settings.Games.Select(g => g.Clone()).ToList();
            var running = await Task.Run(() => GameDetector.RunningGameIds(snapshot));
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            _scanningGames = false;
        }
    }

    // ================================================================== master switch & indicator

    public bool IsEnabled
    {
        get => _settings.Enabled;
        set
        {
            if (_settings.Enabled == value) return;
            _settings.Enabled = value;
            OnPropertyChanged();
            SettingsChanged();
            EnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void ToggleEnabled() => IsEnabled = !IsEnabled;

    public bool ShowIndicator
    {
        get => _settings.ShowIndicator;
        set
        {
            if (_settings.ShowIndicator == value) return;
            _settings.ShowIndicator = value;
            OnPropertyChanged();
            SettingsChanged();
            UpdateIndicator();
        }
    }

    public bool IsIndicatorVisible => _settings.ShowIndicator && _settings.Enabled && _status.State == EngineState.Listening;

    private void UpdateIndicator()
    {
        OnPropertyChanged(nameof(IsIndicatorVisible));
        IndicatorChanged?.Invoke(this, EventArgs.Empty);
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
                ScanGames();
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
        if (_applyHotkey(HotkeyText))
        {
            _settings.ToggleHotkey = HotkeyText;
            HotkeyMessage = $"{HotkeyText} now pauses and resumes Earshot.";
            OnPropertyChanged(nameof(Hotkey));
            SettingsChanged();
        }
        else
        {
            HotkeyMessage = "That shortcut is taken or not valid. Try something like Ctrl+Alt+M.";
        }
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
        UpdateIndicator();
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
