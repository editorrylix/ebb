using System.Text.Json;
using System.Text.Json.Serialization;

namespace Earshot.Core.Settings;

public sealed class AppSettings
{
    public const int CurrentSchema = 2;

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

    public bool StartMinimized { get; set; }
    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>Show the small floating pill while Earshot is listening.</summary>
    public bool ShowIndicator { get; set; } = true;

    public string ToggleHotkey { get; set; } = "Ctrl+Alt+M";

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

        Sensitivity = Math.Clamp(Sensitivity, 0, 1);
        DuckStrength = Math.Clamp(DuckStrength, 0.25, 1.5);
        SchemaVersion = CurrentSchema;
    }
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
