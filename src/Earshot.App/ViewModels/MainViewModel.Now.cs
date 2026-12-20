using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Earshot.Core.Engine;

namespace Earshot.App.ViewModels;

/// <summary>
/// The "Now" page: what Ebb is listening to and why the music is where it is. One row per app that
/// matters right now (what has priority, a call, the music), each with a live level; the track that
/// is playing; the priority modes; and a small tally of the day.
/// </summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<AudioRowViewModel> AudioRows { get; } = new();

    [ObservableProperty] private string _trackTitle = "";
    [ObservableProperty] private string _trackArtist = "";
    [ObservableProperty] private ImageSource? _trackArt;
    [ObservableProperty] private ImageSource? _trackSource;
    [ObservableProperty] private bool _trackPlaying;
    [ObservableProperty] private bool _hasTrack;
    [ObservableProperty] private string _musicLevelText = "Music at full volume";
    [ObservableProperty] private string _whyText = "";

    [ObservableProperty] private string _todayMoments = "0";
    [ObservableProperty] private string _todayLowered = "0 m";
    [ObservableProperty] private string _todayApps = "0";
    [ObservableProperty] private string _todaySince = "";

    private int _moments;
    private double _loweredSeconds;
    private readonly HashSet<string> _heardApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _since = DateTime.Now;

    private void InitNow()
    {
        NowPlaying.Changed += (_, _) => RefreshTrack();
        RefreshTrack();
        TodaySince = $"since {_since:h:mm tt}".ToLowerInvariant();
    }

    private void RefreshTrack()
    {
        HasTrack = NowPlaying.HasTrack;
        TrackTitle = NowPlaying.Title ?? "";
        TrackArtist = NowPlaying.Artist ?? "";
        TrackArt = NowPlaying.Artwork;
        TrackSource = NowPlaying.SourceIcon;
        TrackPlaying = NowPlaying.IsPlaying;
    }

    /// <summary>Play or pause the music; only ever on the user's click.</summary>
    [RelayCommand]
    private Task PlayPause() => NowPlaying.TogglePlayPauseAsync();

    // ------------------------------------------------------------------ modes

    public bool FocusMode
    {
        get => _settings.FocusMode;
        set { if (_settings.FocusMode == value) return; _settings.FocusMode = value; OnPropertyChanged(); SettingsChanged(); }
    }

    public bool CallsMode
    {
        get => _settings.CallsMode;
        set { if (_settings.CallsMode == value) return; _settings.CallsMode = value; OnPropertyChanged(); SettingsChanged(); }
    }

    public bool GameMode
    {
        get => _settings.GameMode;
        set { if (_settings.GameMode == value) return; _settings.GameMode = value; OnPropertyChanged(); SettingsChanged(); }
    }

    // ------------------------------------------------------------------ live

    /// <summary>20 times a second: meters and the music line.</summary>
    private void NowLive(double duckDb)
    {
        double priority = Level(_engine.GameLevelDb), music = Level(_engine.MusicLevelDb);
        foreach (var row in AudioRows)
            row.Level = row.Kind switch
            {
                AudioRowKind.Music => row.IsActive ? music : 0,
                AudioRowKind.Priority => priority,
                _ => 0,
            };

        double percent = Math.Pow(10, -duckDb / 20) * 100;
        MusicLevelText = !_settings.Enabled ? "Music untouched" : duckDb < 0.75 ? "Music at full volume" : $"Music at {percent:0}%";
    }

    /// <summary>Once a second: which apps are in the list, and the day's tally.</summary>
    private void NowSlow()
    {
        TodayMoments = _moments.ToString("N0");
        var lowered = TimeSpan.FromSeconds(_loweredSeconds);
        TodayLowered = lowered.TotalHours >= 1 ? $"{(int)lowered.TotalHours} h {lowered.Minutes} m" : $"{(int)lowered.TotalMinutes} m";
        TodayApps = _heardApps.Count.ToString();
        var status = _status;
        if (status.State == EngineState.Listening && !string.IsNullOrEmpty(status.GameName)) _heardApps.Add(status.GameName!);
        if (!string.IsNullOrEmpty(status.CallName)) _heardApps.Add(status.CallName!);
        if (!DashboardVisible) return; // the rows only matter on screen

        var wanted = new List<(string Key, AudioRowKind Kind, string Name, string Process, string Role)>();
        if (status.State == EngineState.Listening && !string.IsNullOrEmpty(status.GameName))
        {
            _heardApps.Add(status.GameName!);
            wanted.Add(("p:" + status.ProcessName, AudioRowKind.Priority, status.GameName!, status.ProcessName ?? "",
                status.Mode == EngineMode.Game ? "Game · listening for what matters" : "In front · has priority"));
        }
        if (!string.IsNullOrEmpty(status.CallName))
        {
            _heardApps.Add(status.CallName!);
            wanted.Add(("c:" + status.CallName, AudioRowKind.Call, status.CallName!, status.CallName!, "Call · voices come first"));
        }
        foreach (var source in MusicSources.Where(s => s.IsActive))
            wanted.Add(("m:" + source.ProcessName, AudioRowKind.Music, source.Name, source.ProcessName, "Music · steps aside"));

        // Keep rows that are still there (their icons are loaded), add new ones, drop the rest.
        for (int i = AudioRows.Count - 1; i >= 0; i--)
            if (wanted.All(w => w.Key != AudioRows[i].Key)) AudioRows.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            var w = wanted[i];
            int at = AudioRows.ToList().FindIndex(r => r.Key == w.Key);
            if (at < 0) AudioRows.Insert(Math.Min(i, AudioRows.Count), new AudioRowViewModel(w.Key, w.Kind, w.Name, w.Process, w.Role));
            else
            {
                AudioRows[at].Role = w.Role;
                if (at != i && i < AudioRows.Count) AudioRows.Move(at, i);
            }
        }
        foreach (var row in AudioRows.Where(r => r.Kind == AudioRowKind.Music))
        {
            var source = MusicSources.FirstOrDefault(s => "m:" + s.ProcessName == row.Key);
            row.IsActive = source?.IsActive ?? false;
            row.VolumeText = source is null ? "" : $"{source.Current * 100:0}%";
        }
        HasAudioRows = AudioRows.Count > 0;

        string who = status.State == EngineState.Listening ? status.GameName ?? "" : status.CallName ?? "";
        WhyText = _engine.CurrentDuckDb >= 0.75 && who.Length > 0 ? $"{who} has priority" : who.Length > 0 ? $"{who} is in front" : "Nothing needs the floor";
    }

    [ObservableProperty] private bool _hasAudioRows;

    private void CountMoment() => _moments++;

    private static double Level(double db) => db <= -90 ? 0 : Math.Clamp((db + 56) / 46, 0, 1);
}

public enum AudioRowKind { Priority, Call, Music }

/// <summary>One app in the "Listening" list.</summary>
public sealed partial class AudioRowViewModel : ObservableObject
{
    public AudioRowViewModel(string key, AudioRowKind kind, string name, string process, string role)
    {
        Key = key;
        Kind = kind;
        Name = name;
        _role = role;
        var names = new[] { process, name };
        Icon = Services.AppIconService.Request(names, i => Icon = i) ?? Icons.BrandIcons.Tile(names);
    }

    public string Key { get; }
    public AudioRowKind Kind { get; }
    public string Name { get; }
    public bool IsMusic => Kind == AudioRowKind.Music;
    public bool IsPriority => Kind != AudioRowKind.Music;

    [ObservableProperty] private string _role;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasIcon))] private ImageSource? _icon;
    [ObservableProperty] private double _level;
    [ObservableProperty] private string _volumeText = "";
    [ObservableProperty] private bool _isActive = true;
    public bool HasIcon => Icon is not null;
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
}
