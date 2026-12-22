using Earshot.Core.Analysis;

namespace Earshot.Core.Settings;

/// <summary>How much each kind of cue matters, 0 (ignore) to 1 (always duck fully).</summary>
public sealed class CueWeights
{
    public double Footstep { get; set; } = 0.8;
    public double Voice { get; set; } = 0.8;
    public double Utility { get; set; } = 0.6;
    public double Impact { get; set; } = 0.3;

    public double Get(CueCategory category) => category switch
    {
        CueCategory.Footstep => Footstep,
        CueCategory.Voice => Voice,
        CueCategory.Utility => Utility,
        CueCategory.Impact => Impact,
        _ => 0,
    };

    public CueWeights Clone() => (CueWeights)MemberwiseClone();

    public bool SameAs(CueWeights o) =>
        Near(Footstep, o.Footstep) && Near(Voice, o.Voice) && Near(Utility, o.Utility) && Near(Impact, o.Impact);

    internal static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
}

/// <summary>How the music volume reacts. Times in milliseconds, depth in dB.</summary>
public sealed class DuckingSettings
{
    /// <summary>Deepest reduction applied to music, in dB (e.g. 18 dB is about 1/8 the loudness).</summary>
    public double MaxDuckDb { get; set; } = 12;

    /// <summary>Time to reach the ducked level once a cue is heard.</summary>
    public double AttackMs { get; set; } = 70;

    /// <summary>How long the music stays ducked after the last cue.</summary>
    public double HoldMs { get; set; } = 700;

    /// <summary>Time to fade back to full volume.</summary>
    public double ReleaseMs { get; set; } = 1500;

    /// <summary>Stretch the hold time during busy moments so music doesn't pump in and out.</summary>
    public bool AdaptiveHold { get; set; } = true;

    public DuckingSettings Clone() => (DuckingSettings)MemberwiseClone();

    public bool SameAs(DuckingSettings o) =>
        CueWeights.Near(MaxDuckDb, o.MaxDuckDb) && CueWeights.Near(AttackMs, o.AttackMs) && CueWeights.Near(HoldMs, o.HoldMs)
        && CueWeights.Near(ReleaseMs, o.ReleaseMs) && AdaptiveHold == o.AdaptiveHold;
}

/// <summary>
/// A complete listening style: what matters and how the music moves. Ebb ships with presets
/// for every kind of game; customising one is optional.
/// </summary>
public sealed class SoundPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom";
    public string Description { get; set; } = "";
    public CueWeights Weights { get; set; } = new();
    public DuckingSettings Ducking { get; set; } = new();

    /// <summary>Added to the user's personal sensitivity (-0.5..0.5).</summary>
    public double SensitivityOffset { get; set; }

    public bool IsBuiltIn { get; set; }

    public SoundPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        Weights = Weights.Clone(),
        Ducking = Ducking.Clone(),
        SensitivityOffset = SensitivityOffset,
        IsBuiltIn = IsBuiltIn,
    };

    /// <summary>True when the tuning equals <paramref name="other"/>'s (names aside).</summary>
    public bool SameTuningAs(SoundPreset other) =>
        Weights.SameAs(other.Weights) && Ducking.SameAs(other.Ducking) && CueWeights.Near(SensitivityOffset, other.SensitivityOffset);
}

/// <summary>A game Ebb recognises by its process name, and the preset it uses.</summary>
public sealed class GameEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";

    /// <summary>Process names (without .exe), matched case-insensitively.</summary>
    public List<string> Executables { get; set; } = new();

    public string PresetId { get; set; } = BuiltInPresets.BalancedId;
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }

    public bool Matches(string processName) =>
        Executables.Any(e => string.Equals(e, processName, StringComparison.OrdinalIgnoreCase));

    public GameEntry Clone() => new()
    {
        Id = Id,
        Name = Name,
        Executables = new List<string>(Executables),
        PresetId = PresetId,
        Enabled = Enabled,
        IsBuiltIn = IsBuiltIn,
    };
}

/// <summary>An app whose volume Ebb manages.</summary>
public sealed class MusicSource
{
    public string Name { get; set; } = "";

    /// <summary>Process name without .exe, matched case-insensitively.</summary>
    public string ProcessName { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public MusicSource Clone() => (MusicSource)MemberwiseClone();
}

public static class BuiltInPresets
{
    public const string CompetitiveId = "competitive";
    public const string BattleRoyaleId = "battle-royale";
    public const string ArenaId = "arena";
    public const string SurvivalId = "survival";
    public const string BalancedId = "balanced";
    public const string SubtleId = "subtle";
    public const string StoryId = "story";
    public const string StrategyId = "strategy";
    public const string VoiceOnlyId = "voice-only";

    private static SoundPreset P(string id, string name, string description,
        double footstep, double voice, double utility, double impact,
        double depth, double attack, double hold, double release, double sensitivity) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        IsBuiltIn = true,
        Weights = new CueWeights { Footstep = footstep, Voice = voice, Utility = utility, Impact = impact },
        Ducking = new DuckingSettings { MaxDuckDb = depth, AttackMs = attack, HoldMs = hold, ReleaseMs = release },
        SensitivityOffset = sensitivity,
    };

    public static List<SoundPreset> Create() => new()
    {
        P(CompetitiveId, "Competitive", "Every footstep, early and clear. Music drops fast and deep.",
            1.0, 0.85, 0.8, 0.25, 20, 40, 800, 1600, 0.15),
        P(SurvivalId, "Survival", "Tense and quiet. Every rustle and reload matters.",
            1.0, 0.7, 0.85, 0.4, 20, 45, 1100, 2400, 0.2),
        P(BattleRoyaleId, "Battle royale", "Long-range awareness: steps, vehicles, distant fights.",
            0.95, 0.8, 0.6, 0.45, 16, 55, 1000, 2000, 0.1),
        P(ArenaId, "Arena", "Fast fights and ability callouts in hero shooters.",
            0.75, 0.9, 0.85, 0.3, 14, 50, 700, 1400, 0.0),
        P(BalancedId, "Balanced", "A bit of everything. A good start for any game.",
            0.8, 0.8, 0.6, 0.3, 12, 70, 700, 1500, 0.0),
        P(StrategyId, "Strategy", "Pings and callouts over the music, for MOBAs and RTS.",
            0.2, 0.9, 0.8, 0.2, 9, 80, 700, 1500, 0.0),
        P(StoryId, "Story", "Dialogue first, for narrative and open-world games.",
            0.35, 1.0, 0.3, 0.15, 10, 90, 1200, 2200, -0.05),
        P(SubtleId, "Subtle", "Gentle dips you'll barely notice.",
            0.7, 0.7, 0.5, 0.2, 7, 120, 600, 2000, -0.1),
        P(VoiceOnlyId, "Voice only", "Steps aside for voices and comms, nothing else.",
            0.0, 1.0, 0.0, 0.0, 14, 60, 1200, 1800, 0.0),
    };

    private static GameEntry G(string id, string name, string preset, params string[] exes) => new()
    {
        Id = id,
        Name = name,
        PresetId = preset,
        IsBuiltIn = true,
        Executables = exes.ToList(),
    };

    /// <summary>Popular games and their process names. Users can add any other game.</summary>
    public static List<GameEntry> CreateGames() => new()
    {
        G("valorant", "VALORANT", CompetitiveId, "VALORANT-Win64-Shipping"),
        G("cs2", "Counter-Strike 2", CompetitiveId, "cs2"),
        G("r6", "Rainbow Six Siege", CompetitiveId, "RainbowSix", "RainbowSix_Vulkan", "RainbowSix_DX11", "RainbowSixGame"),
        G("thefinals", "The Finals", ArenaId, "Discovery"),
        G("overwatch", "Overwatch 2", ArenaId, "Overwatch"),
        G("rivals", "Marvel Rivals", ArenaId, "Marvel-Win64-Shipping"),
        G("halo", "Halo Infinite", ArenaId, "HaloInfinite"),
        G("destiny2", "Destiny 2", ArenaId, "destiny2"),
        G("helldivers2", "Helldivers 2", ArenaId, "helldivers2"),
        G("apex", "Apex Legends", BattleRoyaleId, "r5apex", "r5apex_dx12"),
        G("fortnite", "Fortnite", BattleRoyaleId, "FortniteClient-Win64-Shipping"),
        G("pubg", "PUBG: Battlegrounds", BattleRoyaleId, "TslGame"),
        G("warzone", "Call of Duty", BattleRoyaleId, "cod", "cod23-cod", "cod24-cod"),
        G("bf2042", "Battlefield 2042", BattleRoyaleId, "BF2042"),
        G("tarkov", "Escape from Tarkov", SurvivalId, "EscapeFromTarkov"),
        G("hunt", "Hunt: Showdown", SurvivalId, "HuntGame"),
        G("rust", "Rust", SurvivalId, "RustClient"),
        G("dayz", "DayZ", SurvivalId, "DayZ_x64"),
        G("arma3", "Arma 3", SurvivalId, "arma3_x64"),
        G("lol", "League of Legends", StrategyId, "League of Legends"),
        G("dota2", "Dota 2", StrategyId, "dota2"),
        G("rocketleague", "Rocket League", BalancedId, "RocketLeague"),
        G("minecraft", "Minecraft", SubtleId, "Minecraft.Windows"),
        G("gta5", "Grand Theft Auto V", StoryId, "GTA5", "GTA5_Enhanced"),
        G("rdr2", "Red Dead Redemption 2", StoryId, "RDR2"),
        G("cyberpunk", "Cyberpunk 2077", StoryId, "Cyberpunk2077"),
        G("eldenring", "Elden Ring", StoryId, "eldenring"),
        G("bg3", "Baldur's Gate 3", StoryId, "bg3", "bg3_dx11"),
    };

    public static List<MusicSource> CreateMusicSources() => new()
    {
        new() { Name = "Spotify", ProcessName = "Spotify" },
        new() { Name = "Apple Music", ProcessName = "AppleMusic" },
        new() { Name = "iTunes", ProcessName = "iTunes" },
        new() { Name = "YouTube Music", ProcessName = "YouTube Music" },
        new() { Name = "YouTube Music Desktop", ProcessName = "YouTube Music Desktop App" },
        new() { Name = "TIDAL", ProcessName = "TIDAL" },
        new() { Name = "Deezer", ProcessName = "Deezer" },
        new() { Name = "Amazon Music", ProcessName = "Amazon Music" },
        new() { Name = "SoundCloud", ProcessName = "SoundCloud" },
        new() { Name = "Sonora", ProcessName = "sonora" },
        new() { Name = "Sonora Soloist", ProcessName = "soloist" },
        new() { Name = "foobar2000", ProcessName = "foobar2000" },
        new() { Name = "MusicBee", ProcessName = "MusicBee" },
        new() { Name = "AIMP", ProcessName = "AIMP" },
        new() { Name = "VLC", ProcessName = "vlc" },
        new() { Name = "Winamp", ProcessName = "winamp" },
        new() { Name = "Media Player", ProcessName = "Microsoft.Media.Player" },
        new() { Name = "Google Chrome", ProcessName = "chrome", Enabled = false },
        new() { Name = "Microsoft Edge", ProcessName = "msedge", Enabled = false },
        new() { Name = "Firefox", ProcessName = "firefox", Enabled = false },
        new() { Name = "Brave", ProcessName = "brave", Enabled = false },
        new() { Name = "Opera / Opera GX", ProcessName = "opera", Enabled = false },
        new() { Name = "Arc", ProcessName = "Arc", Enabled = false },
    };
}
