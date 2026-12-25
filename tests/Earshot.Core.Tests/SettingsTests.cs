using Earshot.Core.Music;
using Earshot.Core.Settings;

namespace Earshot.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "earshot-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RoundTrips_AndKeepsCustomisations()
    {
        var store = new SettingsStore(_dir);
        var settings = new AppSettings { Sensitivity = 0.8 };
        settings.Presets.First(p => p.Id == "competitive").Weights.Impact = 0.05;
        settings.Games.First(g => g.Id == "valorant").PresetId = "subtle";
        settings.MusicSources.Add(new MusicSource { Name = "Custom", ProcessName = "mymusic" });
        store.Save(settings);

        var loaded = store.Load();

        Assert.Equal(0.8, loaded.Sensitivity);
        Assert.Equal(0.05, loaded.GetPreset("competitive").Weights.Impact);
        Assert.Equal("subtle", loaded.Games.First(g => g.Id == "valorant").PresetId);
        Assert.Contains(loaded.MusicSources, s => s.ProcessName == "mymusic");
    }

    [Fact]
    public void CorruptFile_FallsBackToDefaults()
    {
        Directory.CreateDirectory(_dir);
        var store = new SettingsStore(_dir);
        File.WriteAllText(store.SettingsPath, "{ not json");

        var loaded = store.Load();

        Assert.NotEmpty(loaded.Presets);
        Assert.True(File.Exists(store.SettingsPath + ".bad"));
    }

    [Fact]
    public void MissingBuiltInsAreMergedBack()
    {
        var store = new SettingsStore(_dir);
        var settings = new AppSettings();
        settings.Presets.RemoveAll(p => p.Id == "story");
        settings.Games.RemoveAll(g => g.Id == "cs2");
        store.Save(settings);

        var loaded = store.Load();
        Assert.Contains(loaded.Presets, p => p.Id == "story");
        Assert.Contains(loaded.Games, g => g.Id == "cs2");
    }

    [Fact]
    public void VolumeJournal_RoundTrips()
    {
        var journal = new VolumeJournal(_dir);
        journal.Write(new Dictionary<string, float> { ["Spotify"] = 0.65f });
        Assert.Equal(0.65f, journal.Read()["spotify"]);
        journal.Delete();
        Assert.Empty(journal.Read());
    }

    [Fact]
    public void GamePointingAtDeletedPreset_FallsBackToDefault()
    {
        var store = new SettingsStore(_dir);
        var settings = new AppSettings();
        settings.Games.First(g => g.Id == "cs2").PresetId = "deleted-preset";
        store.Save(settings);

        var loaded = store.Load();
        Assert.Equal(loaded.DefaultPresetId, loaded.Games.First(g => g.Id == "cs2").PresetId);
    }

    [Fact]
    public void ForcedPresetWinsOverGamePreset()
    {
        var settings = new AppSettings { ForcePresetId = "story" };
        var valorant = settings.Games.First(g => g.Id == "valorant");
        Assert.Equal("story", settings.PresetFor(valorant).Id);
        settings.ForcePresetId = null;
        Assert.Equal("competitive", settings.PresetFor(valorant).Id);
        Assert.Equal(settings.DefaultPresetId, settings.PresetFor(null).Id);
    }

    [Fact]
    public void BuiltInSonoraSources_AreMergedIntoExistingSettings()
    {
        Assert.Contains(new AppSettings().MusicSources, s => s.ProcessName == "sonora" && s.Name == "Sonora" && s.Enabled);
        Assert.Contains(new AppSettings().MusicSources, s => s.ProcessName == "soloist" && s.Name == "Sonora Soloist" && s.Enabled);

        var settings = new AppSettings();
        settings.MusicSources.RemoveAll(s => s.ProcessName is "sonora" or "soloist");
        settings.MergeDefaults();

        Assert.Contains(settings.MusicSources, s => s.ProcessName == "sonora" && s.Name == "Sonora" && s.Enabled);
        Assert.Contains(settings.MusicSources, s => s.ProcessName == "soloist" && s.Name == "Sonora Soloist" && s.Enabled);
    }

    [Fact]
    public void BuiltInLibrary_IsConsistent()
    {
        var settings = new AppSettings();
        Assert.True(settings.Presets.Count >= 8);
        Assert.Equal(settings.Presets.Count, settings.Presets.Select(p => p.Id).Distinct().Count());
        Assert.Equal(settings.Games.Count, settings.Games.Select(g => g.Id).Distinct().Count());
        Assert.All(settings.Games, g => Assert.Contains(settings.Presets, p => p.Id == g.PresetId));
        Assert.All(settings.Games, g => Assert.NotEmpty(g.Executables));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
