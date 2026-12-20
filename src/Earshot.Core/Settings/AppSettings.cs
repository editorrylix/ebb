using System.Text.Json;
using System.Text.Json.Serialization;

namespace Earshot.Core.Settings;

public sealed class AppSettings
{
    public const int CurrentSchema = 4;

    public int SchemaVersion { get; set; } = CurrentSchema;

    /// <summary>Master switch for ducking.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Personal sensitivity, 0 (only obvious sounds) to 1 (very faint sounds).</summary>
    public double Sensitivity { get; set; } = 0.5;

    /// <summary>Scales every preset's maximum duck depth (0.25..1.5).</summary>
    public double DuckStrength { get; set; } = 1.0;

    /// <summary>Preset for games Earshot recognises that have no preset of their own.</summary>
    public string DefaultPresetId { get; set; } = BuiltInPresets.BalancedId;

    /// <summary>When set, this preset is used for every game.</summary>
    public string? ForcePresetId { get; set; }

    public List<SoundPreset> Presets { get; set; } = BuiltInPresets.Create();
    public List<GameEntry> Games { get; set; } = BuiltInPresets.CreateGames();
    public List<MusicSource> MusicSources { get; set; } = BuiltInPresets.CreateMusicSources();

    // ---- Modes: what gets priority over the music ----

    /// <summary>Focus mode: the app in front gets priority while it plays sound (videos, lessons, editors).</summary>
    public bool FocusMode { get; set; } = true;

    /// <summary>Calls mode: voice apps get priority while someone speaks, wherever they are.</summary>
    public bool CallsMode { get; set; } = true;

    /// <summary>Game mode: recognised games get cue-aware ducking (footsteps, voices, abilities).</summary>
    public bool GameMode { get; set; } = true;

    /// <summary>How the music moves for the app in front.</summary>
    public DuckingSettings FocusDucking { get; set; } = ModeDefaults.Focus();

    /// <summary>How the music moves while someone speaks in a call.</summary>
    public DuckingSettings CallDucking { get; set; } = ModeDefaults.Call();

    /// <summary>Process names (without .exe) treated as call apps.</summary>
    public List<string> CallApps { get; set; } = ModeDefaults.CallApps();

    /// <summary>Per-app overrides for Focus mode.</summary>
    public List<AppRule> AppRules { get; set; } = new();

    public bool StartMinimized { get; set; }
    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>Show the small floating pill while Earshot is listening.</summary>
    public bool ShowIndicator { get; set; } = true;

    public string ToggleHotkey { get; set; } = "Ctrl+Alt+M";

    /// <summary>Hotkey that holds the music right down until pressed again (for clutch moments).</summary>
    public string ClutchHotkey { get; set; } = "Ctrl+Alt+N";

    /// <summary>How far clutch mode lowers the music, in dB.</summary>
    public double ClutchDepthDb { get; set; } = 30;

    /// <summary>"system", "light" or "dark".</summary>
    public string Theme { get; set; } = "system";

    /// <summary>Where the floating island sits: docked to the "top", "bottom", "left" or "right" edge, or "free" wherever it was dragged.</summary>
    public string IslandPosition { get; set; } = "top";

    /// <summary>
    /// Where the island was last put: the top-centre of its compact pill, in screen DIPs across the
    /// whole desktop. Null means the centre of the primary screen. Restored onto the nearest screen.
    /// </summary>
    public double? IslandX { get; set; }
    public double? IslandY { get; set; }

    /// <summary>"always" (while listening), "activity" (only when something happens) or "off".</summary>
    public string IslandMode { get; set; } = "always";

    /// <summary>Show the song that's playing in the island.</summary>
    public bool IslandNowPlaying { get; set; } = true;

    /// <summary>Show the small ducking pill over games (clutch and the game's hello always show).</summary>
    public bool IslandInGames { get; set; } = true;

    /// <summary>Process names the user said are not games, so Earshot stops suggesting them.</summary>
    public List<string> IgnoredSuggestions { get; set; } = new();

    public bool HasSeenWelcome { get; set; }

    /// <summary>The Focus-mode rule for a process: "auto", "voice" or "never".</summary>
    public string RuleFor(string processName) =>
        AppRules.FirstOrDefault(r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase))?.Mode ?? AppRule.Auto;

    public bool IsCallApp(string processName) =>
        CallApps.Any(c => string.Equals(c, processName, StringComparison.OrdinalIgnoreCase));

    public bool IsMusicSource(string processName) =>
        MusicSources.Any(s => s.Enabled && string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase));

    public SoundPreset GetPreset(string? id) =>
        Presets.FirstOrDefault(p => p.Id == id)
        ?? Presets.FirstOrDefault(p => p.Id == DefaultPresetId)
        ?? Presets.FirstOrDefault(p => p.Id == BuiltInPresets.BalancedId)
        ?? Presets.First();

    /// <summary>The preset that applies to <paramref name="game"/> (or to no game).</summary>
    public SoundPreset PresetFor(GameEntry? game) =>
        GetPreset(ForcePresetId ?? game?.PresetId ?? DefaultPresetId);

    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, SettingsStore.JsonOptions);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions)!;
    }

    /// <summary>Adds built-in presets, games and sources missing from older settings files.</summary>
    public void MergeDefaults()
    {
        foreach (var preset in BuiltInPresets.Create())
            if (Presets.All(p => p.Id != preset.Id))
                Presets.Add(preset);

        foreach (var game in BuiltInPresets.CreateGames())
            if (Games.All(g => g.Id != game.Id))
                Games.Add(game);

        foreach (var source in BuiltInPresets.CreateMusicSources())
            if (MusicSources.All(s => !string.Equals(s.ProcessName, source.ProcessName, StringComparison.OrdinalIgnoreCase)))
                MusicSources.Add(source);

        foreach (var game in Games)
            if (Presets.All(p => p.Id != game.PresetId))
                game.PresetId = DefaultPresetId;

        if (Presets.All(p => p.Id != DefaultPresetId)) DefaultPresetId = BuiltInPresets.BalancedId;
        if (ForcePresetId is not null && Presets.All(p => p.Id != ForcePresetId)) ForcePresetId = null;

        if (Theme is not ("system" or "light" or "dark")) Theme = "system";
        if (IslandPosition is not ("top" or "bottom" or "left" or "right" or "free")) IslandPosition = "top";
        if (IslandX is { } ix && (double.IsNaN(ix) || double.IsInfinity(ix))) IslandX = null;
        if (IslandY is { } iy && (double.IsNaN(iy) || double.IsInfinity(iy))) IslandY = null;
        if (IslandMode is not ("always" or "activity" or "off")) IslandMode = "always";
        if (!ShowIndicator && IslandMode == "always" && SchemaVersion < CurrentSchema) IslandMode = "off";
        IgnoredSuggestions ??= new();
        FocusDucking ??= ModeDefaults.Focus();
        CallDucking ??= ModeDefaults.Call();
        AppRules ??= new();
        if (CallApps is null || CallApps.Count == 0 && SchemaVersion < 4) CallApps = ModeDefaults.CallApps();
        AppRules.RemoveAll(r => string.IsNullOrWhiteSpace(r.ProcessName) || r.Mode is not (AppRule.Auto or AppRule.Voice or AppRule.Never));
        FocusDucking.MaxDuckDb = Math.Clamp(FocusDucking.MaxDuckDb, 3, 40);
        CallDucking.MaxDuckDb = Math.Clamp(CallDucking.MaxDuckDb, 3, 40);
        ClutchDepthDb = Math.Clamp(ClutchDepthDb, 6, 60);
        Sensitivity = Math.Clamp(Sensitivity, 0, 1);
        DuckStrength = Math.Clamp(DuckStrength, 0.25, 1.5);
        SchemaVersion = CurrentSchema;
    }
}

/// <summary>How Focus mode treats one app.</summary>
public sealed class AppRule
{
    public const string Auto = "auto";   // any sound it plays lowers the music
    public const string Voice = "voice"; // only speech lowers the music (podcasts in the background, meetings)
    public const string Never = "never"; // the app never takes priority

    public string ProcessName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = Auto;

    public AppRule Clone() => (AppRule)MemberwiseClone();
}

public static class ModeDefaults
{
    /// <summary>Softer and slower than games: a video should feel like the music politely stepping back.</summary>
    public static DuckingSettings Focus() => new() { MaxDuckDb = 14, AttackMs = 220, HoldMs = 900, ReleaseMs = 1400, AdaptiveHold = false };

    /// <summary>Quick to clear the way for a voice, gentle to come back between sentences.</summary>
    public static DuckingSettings Call() => new() { MaxDuckDb = 16, AttackMs = 110, HoldMs = 800, ReleaseMs = 1100, AdaptiveHold = true };

    public static List<string> CallApps() => new()
    {
        "Discord", "DiscordPTB", "DiscordCanary", "Zoom", "ms-teams", "Teams", "Slack", "Skype", "CiscoCollabHost",
        "webex", "WhatsApp", "Telegram", "Signal", "TeamSpeak", "ts3client_win64", "Mumble", "Guilded",
    };
}

public sealed class SettingsStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public SettingsStore(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory;
    }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Earshot");

    public string Directory { get; }
    public string SettingsPath => Path.Combine(Directory, "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (settings is not null)
                {
                    settings.MergeDefaults();
                    return settings;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Keep a copy of the unreadable file and start fresh rather than refusing to run.
            try { File.Copy(SettingsPath, SettingsPath + ".bad", overwrite: true); } catch { }
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}
