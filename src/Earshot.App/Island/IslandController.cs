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
}

/// <summary>A short message the island expands to show, e.g. "Listening to VALORANT".</summary>
public sealed record IslandAnnouncement(string Title, string Subtitle, string Glyph, Color Tint, double Until);

/// <summary>
/// Everything both islands (the floating one and the one on the dashboard) need to know. Views
/// read live levels straight from the engine every frame; this object carries the slower state.
/// </summary>
public sealed class IslandController
{
    public static readonly Color Violet = Color.FromRgb(0x9B, 0x87, 0xF5);
    public static readonly Color Green = Color.FromRgb(0x4C, 0xD9, 0x8F);
    public static readonly Color Amber = Color.FromRgb(0xF2, 0xB2, 0x4C);
    public static readonly Color Red = Color.FromRgb(0xF2, 0x6B, 0x6E);

    public IslandController(AdaptiveAudioEngine engine, NowPlayingService nowPlaying)
    {
        Engine = engine;
        NowPlaying = nowPlaying;
        nowPlaying.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    public AdaptiveAudioEngine Engine { get; }
    public NowPlayingService NowPlaying { get; }

    public EngineState State { get; private set; } = EngineState.Starting;
    public string GameName { get; private set; } = "";
    public string PresetName { get; private set; } = "";
    public bool Enabled { get; private set; } = true;
    public bool Clutch { get; private set; }
    public string Hotkey { get; set; } = "Ctrl+Alt+M";
    public string ClutchHotkey { get; set; } = "Ctrl+Alt+N";
    public bool ShowNowPlaying { get; set; } = true;
    public int GameCount { get; set; }
    public IslandAnnouncement? Announcement { get; private set; }

    /// <summary>Structural change (state, names, track); views re-layout.</summary>
    public event EventHandler? Changed;

    /// <summary>A cue the engine judged, delivered on the UI thread.</summary>
    public event EventHandler<CueEvent>? Cue;

    public void Update(EngineStatus status, bool enabled, bool clutch)
    {
        var previousState = State;
        var previousGame = GameName;
        bool previousClutch = Clutch;
        bool previousEnabled = Enabled;

        State = status.State;
        GameName = status.GameName ?? "";
        PresetName = status.PresetName;
        Enabled = enabled;
        Clutch = clutch;

        if (status.State == EngineState.Listening && (previousState != EngineState.Listening || previousGame != GameName))
            Announce($"Listening to {GameName}", $"{PresetName} preset", "\uE7FC", Green);
        else if (clutch && !previousClutch)
            Announce("Clutch mode", $"Music held right down · {ClutchHotkey} to release", "\uE72E", Red, 2.4);
        else if (!clutch && previousClutch)
            Announce("Clutch off", "Your music is coming back", "\uE72E", Violet, 1.6);
        else if (!enabled && previousEnabled)
            Announce("Earshot paused", $"Music stays at your volume · {Hotkey} to resume", "\uE769", Amber);
        else if (enabled && !previousEnabled)
            Announce("Earshot is back on", status.State == EngineState.Listening ? $"Listening to {GameName}" : "Waiting for a game", "\uE768", Green, 1.8);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void PresetChanged(string presetName)
    {
        if (presetName == PresetName) return;
        PresetName = presetName;
        if (State == EngineState.Listening) Announce(presetName, $"Preset for {GameName}", "\uE9E9", Violet, 1.8);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Announce(string title, string subtitle, string glyph, Color tint, double seconds = 2.6)
    {
        Announcement = new IslandAnnouncement(title, subtitle, glyph, tint, FrameTicker.Now + seconds);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void PushCue(CueEvent cue) => Cue?.Invoke(this, cue);

    /// <summary>Raised when what the islands should show may have changed (e.g. ducking started).</summary>
    public event EventHandler? KindMayHaveChanged;

    private IslandKind _lastOverlayKind, _lastHostedKind;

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
        if (!Enabled) return IslandKind.Paused;
        if (State != EngineState.Listening) return IslandKind.Waiting;
        return Engine.CurrentDuckDb >= 0.75 ? IslandKind.Ducking : IslandKind.Listening;
    }

    /// <summary>Whether the floating island has anything to show in the given mode.</summary>
    public bool WantsOverlay(string mode)
    {
        if (mode == "off") return false;
        var kind = Kind(hosted: false);
        return kind switch
        {
            IslandKind.Announce or IslandKind.Clutch or IslandKind.Ducking => true,
            IslandKind.Listening => mode == "always",
            _ => false,
        };
    }

    public static Color CueColor(CueCategory category) => category switch
    {
        CueCategory.Footstep => Color.FromRgb(0xF2, 0xB2, 0x4C),
        CueCategory.Voice => Color.FromRgb(0x2D, 0xD4, 0xCF),
        CueCategory.Utility => Color.FromRgb(0x6E, 0x9B, 0xF5),
        _ => Color.FromRgb(0xF2, 0x6B, 0x8E),
    };

    public static string CueLabel(CueCategory category) => category switch
    {
        CueCategory.Footstep => "Footsteps",
        CueCategory.Voice => "Voice",
        CueCategory.Utility => "Reload or ability",
        _ => "Gunfire",
    };
}
