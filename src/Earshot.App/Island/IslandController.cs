using System.Windows.Media;
using Earshot.App.Motion;
using Earshot.App.Services;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;

namespace Earshot.App.Island;

public enum IslandKind
{
    Hidden,
    Waiting,
    Listening,
    Ducking,
    Clutch,
    Paused,
    Announce,
    /// <summary>No game, but music is playing: the floating island becomes a mini player.</summary>
    Music,
}

/// <summary>A short message the island expands to show, e.g. "Listening to VALORANT". <c>Icon</c> is Lucide path data.</summary>
public sealed record IslandAnnouncement(string Title, string Subtitle, string Icon, Color Tint, double Until);

/// <summary>
/// Everything both islands (the floating one and the one on the dashboard) need to know. Views
/// read live levels straight from the engine every frame; this object carries the slower state.
/// </summary>
public sealed class IslandController
{
    // System colours tuned for a black island.
    public static readonly Color Blue = Color.FromRgb(0x0A, 0x84, 0xFF);
    public static readonly Color Green = Color.FromRgb(0x30, 0xD1, 0x58);
    public static readonly Color Amber = Color.FromRgb(0xFF, 0x9F, 0x0A);
    public static readonly Color Red = Color.FromRgb(0xFF, 0x45, 0x3A);
    public static readonly Color White = Color.FromRgb(0xF4, 0xF4, 0xF5);

    public IslandController(AdaptiveAudioEngine engine, NowPlayingService nowPlaying)
    {
        Engine = engine;
        NowPlaying = nowPlaying;
        nowPlaying.Changed += (_, _) =>
        {
            if (nowPlaying.IsPlaying) _lastPlayingAt = FrameTicker.Now;
            Changed?.Invoke(this, EventArgs.Empty);
        };
    }

    public AdaptiveAudioEngine Engine { get; }
    public NowPlayingService NowPlaying { get; }

    public EngineState State { get; private set; } = EngineState.Starting;
    /// <summary>Display name of whatever has priority: the game, or the app in front.</summary>
    public string GameName { get; private set; } = "";
    public EngineMode Mode { get; private set; }
    public string? CallName { get; private set; }
    public string PresetName { get; private set; } = "";

    /// <summary>The dashboard is open and in front; the floating island steps away until it isn't.</summary>
    public bool DashboardActive
    {
        get => _dashboardActive;
        set
        {
            if (_dashboardActive == value) return;
            _dashboardActive = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
    private bool _dashboardActive;

    /// <summary>A recognised game is being listened to (cue-aware ducking, sessions, presets).</summary>
    public bool InGame => Enabled && State == EngineState.Listening && Mode == EngineMode.Game;
    public bool Enabled { get; private set; } = true;
    public bool Clutch { get; private set; }
    public string Hotkey { get; set; } = "Ctrl+Alt+M";
    public string ClutchHotkey { get; set; } = "Ctrl+Alt+N";
    public bool ShowNowPlaying { get; set; } = true;
    public int GameCount { get; set; }
    public IslandAnnouncement? Announcement { get; private set; }

    /// <summary>How far the music is down right now (dB). Snapshot tests can pin it.</summary>
    public double DuckDb => DuckOverride ?? Engine.CurrentDuckDb;
    internal double? DuckOverride { get; set; }

    /// <summary>Structural change (state, names, track); views re-layout.</summary>
    public event EventHandler? Changed;

    /// <summary>A cue the engine judged, delivered on the UI thread.</summary>
    public event EventHandler<CueEvent>? Cue;

    public void Update(EngineStatus status, bool enabled, bool clutch)
    {
        var previousState = State;
        var previousGame = GameName;
        var previousMode = Mode;
        bool previousClutch = Clutch;
        bool previousEnabled = Enabled;

        State = status.State;
        GameName = status.GameName ?? "";
        Mode = status.State == EngineState.Listening ? status.Mode : EngineMode.Idle;
        CallName = status.CallName;
        PresetName = status.PresetName;
        Enabled = enabled;
        Clutch = clutch;

        // Only a game gets a hello: following the window in front happens all day and should stay silent.
        if (Mode == EngineMode.Game && ShowInGames && (previousMode != EngineMode.Game || previousGame != GameName))
            Announce(GameName, "Game mode · listening for what matters", Icons.Lucide.Gamepad2, Green);
        else if (clutch && !previousClutch)
            Announce("Clutch mode", $"Music held right down · {ClutchHotkey} to release", Icons.Lucide.Lock, Red, 2.4);
        else if (!clutch && previousClutch)
            Announce("Clutch off", "Your music is coming back", Icons.Lucide.LockOpen, White, 1.6);
        else if (!enabled && previousEnabled)
            Announce("Ebb paused", $"Music stays at your volume · {Hotkey} to resume", Icons.Lucide.Pause, Amber);
        else if (enabled && !previousEnabled)
            Announce("Ebb is back on", Mode == EngineMode.Game ? $"Game mode · {GameName}" : "Your music steps aside for what matters", Icons.Lucide.Play, Green, 1.8);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void PresetChanged(string presetName)
    {
        if (presetName == PresetName) return;
        PresetName = presetName;
        if (InGame && ShowInGames) Announce(presetName, $"Preset for {GameName}", Icons.Lucide.SlidersHorizontal, White, 1.8);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Announce(string title, string subtitle, string icon, Color tint, double seconds = 2.6)
    {
        Announcement = new IslandAnnouncement(title, subtitle, icon, tint, FrameTicker.Now + seconds);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void PushCue(CueEvent cue) => Cue?.Invoke(this, cue);

    /// <summary>Raised when what the islands should show may have changed (e.g. ducking started).</summary>
    public event EventHandler? KindMayHaveChanged;

    private IslandKind _lastOverlayKind, _lastHostedKind;
    private double _lastPlayingAt = double.NegativeInfinity;

    /// <summary>Music is playing, or was paused only moments ago (the mini player lingers like the real one).</summary>
    public bool MusicActive => ShowNowPlaying && NowPlaying.HasTrack
                               && (NowPlaying.IsPlaying || FrameTicker.Now - _lastPlayingAt < 8);

    /// <summary>Called a few times a second so sleeping islands notice level-driven changes.</summary>
    public void Poll()
    {
        var overlay = Kind(hosted: false);
        var hosted = Kind(hosted: true);
        if (overlay == _lastOverlayKind && hosted == _lastHostedKind) return;
        _lastOverlayKind = overlay;
        _lastHostedKind = hosted;
        KindMayHaveChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>What the island should be showing right now.</summary>
    public IslandKind Kind(bool hosted)
    {
        if (!hosted && Announcement is { } a && a.Until > FrameTicker.Now) return IslandKind.Announce;
        if (Clutch) return IslandKind.Clutch;
        if (InGame)
        {
            if (!hosted && !ShowInGames) return IslandKind.Hidden;
            return DuckVisible() ? IslandKind.Ducking : IslandKind.Listening;
        }
        // Outside games the island only speaks up while the music is actually stepping aside.
        if (Enabled && DuckVisible()) return IslandKind.Ducking;
        if (!hosted && MusicActive) return IslandKind.Music;
        return Enabled ? IslandKind.Waiting : IslandKind.Paused;
    }

    private bool _showInGames = true;

    /// <summary>Show the floating pill while a game is running (clutch still shows).</summary>
    public bool ShowInGames
    {
        get => _showInGames;
        set
        {
            if (_showInGames == value) return;
            _showInGames = value;
            Changed?.Invoke(this, EventArgs.Empty);
            KindMayHaveChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Dips this deep are worth showing; once shown, the pill stays a moment so it never flickers.</summary>
    public const double VisibleDuckDb = 4;
    private const double DuckHoldSeconds = 1.0;
    private double _duckSeenAt = double.NegativeInfinity;

    private bool DuckVisible()
    {
        double now = FrameTicker.Now;
        if (DuckDb >= VisibleDuckDb)
        {
            _duckSeenAt = now;
            return true;
        }
        return DuckDb >= 0.75 && now - _duckSeenAt < DuckHoldSeconds;
    }

    /// <summary>Whether the floating island has anything to show in the given mode.</summary>
    public bool WantsOverlay(string mode)
    {
        if (mode == "off" || DashboardActive) return false;
        var kind = Kind(hosted: false);
        return kind switch
        {
            IslandKind.Announce or IslandKind.Clutch or IslandKind.Ducking => true,
            IslandKind.Listening or IslandKind.Music => mode == "always",
            _ => false,
        };
    }

    public static Color CueColor(CueCategory category) => category switch
    {
        CueCategory.Footstep => Color.FromRgb(0xFF, 0x9F, 0x0A),
        CueCategory.Voice => Color.FromRgb(0x64, 0xD2, 0xFF),
        CueCategory.Utility => Color.FromRgb(0x30, 0xD1, 0x58),
        _ => Color.FromRgb(0xFF, 0x45, 0x3A),
    };

    public static string CueIcon(CueCategory category) => category switch
    {
        CueCategory.Footstep => Icons.Lucide.Footprints,
        CueCategory.Voice => Icons.Lucide.Mic,
        CueCategory.Utility => Icons.Lucide.Zap,
        _ => Icons.Lucide.Flame,
    };

    public static string CueLabel(CueCategory category) => category switch
    {
        CueCategory.Footstep => "Footsteps",
        CueCategory.Voice => "Voice",
        CueCategory.Utility => "Reload or ability",
        _ => "Gunfire",
    };
}
