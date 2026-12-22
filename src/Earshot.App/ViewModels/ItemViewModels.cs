using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Earshot.Core.Analysis;
using Earshot.Core.Settings;

namespace Earshot.App.ViewModels;

/// <summary>One sound preset. Edits go straight into the model and are reported through <c>changed</c>.</summary>
public sealed partial class PresetViewModel : ObservableObject
{
    private static readonly Dictionary<string, SoundPreset> Defaults = BuiltInPresets.Create().ToDictionary(p => p.Id);
    private readonly Action _changed;

    public PresetViewModel(SoundPreset model, Action changed)
    {
        Model = model;
        _changed = changed;
        Weights = new[]
        {
            new WeightItem("Steps", Theme.Brush("Footstep")),
            new WeightItem("Voice", Theme.Brush("Voice")),
            new WeightItem("Utility", Theme.Brush("Utility")),
            new WeightItem("Gunfire", Theme.Brush("Impact")),
        };
        RefreshWeights();
    }

    public SoundPreset Model { get; }
    public string Id => Model.Id;
    public bool IsBuiltIn => Model.IsBuiltIn;
    public bool IsCustom => !Model.IsBuiltIn;
    public IReadOnlyList<WeightItem> Weights { get; }

    /// <summary>A built-in preset whose tuning the user has changed.</summary>
    public bool IsCustomized => Model.IsBuiltIn && Defaults.TryGetValue(Model.Id, out var d) && !Model.SameTuningAs(d);

    public string Name { get => Model.Name; set => Set(Model.Name, value, v => Model.Name = v); }
    public string Description { get => Model.Description; set => Set(Model.Description, value, v => Model.Description = v); }

    public double MaxDuckDb { get => Model.Ducking.MaxDuckDb; set => Set(Model.Ducking.MaxDuckDb, value, v => Model.Ducking.MaxDuckDb = v); }
    public double AttackMs { get => Model.Ducking.AttackMs; set => Set(Model.Ducking.AttackMs, value, v => Model.Ducking.AttackMs = v); }
    public double HoldMs { get => Model.Ducking.HoldMs; set => Set(Model.Ducking.HoldMs, value, v => Model.Ducking.HoldMs = v); }
    public double ReleaseMs { get => Model.Ducking.ReleaseMs; set => Set(Model.Ducking.ReleaseMs, value, v => Model.Ducking.ReleaseMs = v); }
    public bool AdaptiveHold { get => Model.Ducking.AdaptiveHold; set => Set(Model.Ducking.AdaptiveHold, value, v => Model.Ducking.AdaptiveHold = v); }
    public double SensitivityOffset { get => Model.SensitivityOffset; set => Set(Model.SensitivityOffset, value, v => Model.SensitivityOffset = v); }

    public double Footstep { get => Model.Weights.Footstep; set => Set(Model.Weights.Footstep, value, v => Model.Weights.Footstep = v); }
    public double Voice { get => Model.Weights.Voice; set => Set(Model.Weights.Voice, value, v => Model.Weights.Voice = v); }
    public double Utility { get => Model.Weights.Utility; set => Set(Model.Weights.Utility, value, v => Model.Weights.Utility = v); }
    public double Impact { get => Model.Weights.Impact; set => Set(Model.Weights.Impact, value, v => Model.Weights.Impact = v); }

    /// <summary>Number of library games set to this preset.</summary>
    [ObservableProperty] private int _usedBy;

    /// <summary>The preset Ebb is using right now.</summary>
    [ObservableProperty] private bool _isActive;

    public string UsedByText => UsedBy switch { 0 => "Not used by any game", 1 => "Used by 1 game", _ => $"Used by {UsedBy} games" };
    public string UsedByShort => UsedBy switch { 0 => "No games", 1 => "1 game", _ => $"{UsedBy} games" };
    partial void OnUsedByChanged(int value)
    {
        OnPropertyChanged(nameof(UsedByText));
        OnPropertyChanged(nameof(UsedByShort));
    }

    public string Summary => $"-{MaxDuckDb:0} dB · back in {ReleaseMs / 1000:0.#}s";

    public void ResetToDefault()
    {
        if (!Defaults.TryGetValue(Model.Id, out var d)) return;
        Model.Weights = d.Weights.Clone();
        Model.Ducking = d.Ducking.Clone();
        Model.SensitivityOffset = d.SensitivityOffset;
        RefreshWeights();
        OnPropertyChanged(string.Empty);
        _changed();
    }

    private void RefreshWeights()
    {
        Weights[0].Value = Footstep;
        Weights[1].Value = Voice;
        Weights[2].Value = Utility;
        Weights[3].Value = Impact;
    }

    private void Set<T>(T current, T value, Action<T> assign, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(IsCustomized));
        OnPropertyChanged(nameof(Summary));
        RefreshWeights();
        _changed();
    }
}

public sealed partial class WeightItem : ObservableObject
{
    public WeightItem(string label, Brush brush)
    {
        Label = label;
        Brush = brush;
    }

    public string Label { get; }
    public Brush Brush { get; }
    [ObservableProperty] private double _value;
}

/// <summary>A game in the library.</summary>
public sealed partial class GameViewModel : ObservableObject
{
    private readonly Action _changed;
    private PresetViewModel _preset;

    public GameViewModel(GameEntry model, PresetViewModel preset, Action changed)
    {
        Model = model;
        _preset = preset;
        _changed = changed;
        LoadIcon();
    }

    /// <summary>The game's own icon, once found.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasIcon))] private ImageSource? _icon;
    public bool HasIcon => Icon is not null;

    private void LoadIcon() => Icon ??= Services.AppIconService.Request(Model.Executables, i => Icon = i)
                                    ?? Icons.BrandIcons.Tile(Model.Executables.Prepend(Model.Id));

    // A game that wasn't installed in a findable place gets its icon the first time it runs.
    partial void OnIsRunningChanged(bool value) { if (value && Icon is null) LoadIcon(); }

    public GameEntry Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public bool IsCustom => !Model.IsBuiltIn;
    public string Initial => Model.Name.Length > 0 ? char.ToUpperInvariant(Model.Name[0]).ToString() : "?";
    public string ExecutableText => Model.Executables.Count > 0 ? Model.Executables[0] + ".exe" : "No program set";

    public PresetViewModel Preset
    {
        get => _preset;
        set
        {
            if (value is null || ReferenceEquals(value, _preset)) return;
            _preset = value;
            Model.PresetId = value.Id;
            OnPropertyChanged();
            _changed();
        }
    }

    public bool Enabled
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged();
            _changed();
        }
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowRunning))] private bool _isRunning;

    public bool ShowRunning => IsRunning && !IsActive;

    /// <summary>Ebb is listening to this game right now.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowRunning))] private bool _isActive;

    /// <summary>Set without reporting a change (used when a preset is deleted).</summary>
    public void SetPresetSilently(PresetViewModel preset)
    {
        _preset = preset;
        Model.PresetId = preset.Id;
        OnPropertyChanged(nameof(Preset));
    }
}

public sealed partial class MusicSourceViewModel : ObservableObject
{
    private readonly Action _changed;

    public MusicSourceViewModel(MusicSource model, Action changed)
    {
        Model = model;
        _changed = changed;
        Icon = Services.AppIconService.Request(new[] { model.ProcessName }, i => Icon = i)
               ?? Icons.BrandIcons.Tile(new[] { model.ProcessName });
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasIcon))] private ImageSource? _icon;
    public bool HasIcon => Icon is not null;

    partial void OnIsActiveChanged(bool value) { if (value && Icon is null) Icon = Services.AppIconService.Request(new[] { Model.ProcessName }, i => Icon = i); }

    public MusicSource Model { get; }
    public string Name => Model.Name;
    public string ProcessName => Model.ProcessName;
    public string Initial => Model.Name.Length > 0 ? char.ToUpperInvariant(Model.Name[0]).ToString() : "?";

    public bool Enabled
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged();
            _changed();
        }
    }

    /// <summary>The app has an audio session Ebb is managing.</summary>
    [ObservableProperty] private bool _isActive;

    /// <summary>Volume the user chose (0..1) and what Ebb has it at now.</summary>
    [ObservableProperty] private double _baseline;
    [ObservableProperty] private double _current;

    public string VolumeText => IsActive ? $"{Current * 100:0}% of {Baseline * 100:0}%" : "";
    partial void OnCurrentChanged(double value) => OnPropertyChanged(nameof(VolumeText));
    partial void OnBaselineChanged(double value) => OnPropertyChanged(nameof(VolumeText));
    partial void OnIsActiveChanged(bool oldValue, bool newValue) => OnPropertyChanged(nameof(VolumeText));
}

/// <summary>One cue in the "Recent sounds" list.</summary>
public sealed partial class RecentCueViewModel : ObservableObject
{
    public RecentCueViewModel(CueCategory category, double time, double importance, double duckDb)
    {
        Category = category;
        Time = time;
        Importance = importance;
        (Title, Brush) = category switch
        {
            CueCategory.Footstep => ("Footsteps", Theme.Brush("Footstep")),
            CueCategory.Voice => ("Voice", Theme.Brush("Voice")),
            CueCategory.Utility => ("Reload or ability", Theme.Brush("Utility")),
            _ => ("Gunfire or explosion", Theme.Brush("Impact")),
        };
        Outcome = importance < 0.02 ? "Let the music play" : $"Lowered music {Math.Max(1, duckDb):0} dB";
    }

    public CueCategory Category { get; }
    public double Time { get; }
    public double Importance { get; }
    public string Title { get; }
    public Brush Brush { get; }
    public string Outcome { get; }
    public bool Mattered => Importance >= 0.02;

    [ObservableProperty] private string _ago = "now";

    public void UpdateAgo(double now)
    {
        double age = now - Time;
        Ago = age < 2 ? "now" : age < 60 ? $"{age:0}s" : $"{age / 60:0}m";
    }
}

/// <summary>Live legend entry for one cue type.</summary>
public sealed partial class CueStatViewModel : ObservableObject
{
    public CueStatViewModel(CueCategory category, string title, Brush brush)
    {
        Category = category;
        Title = title;
        Brush = brush;
    }

    public CueCategory Category { get; }
    public string Title { get; }
    public Brush Brush { get; }
    [ObservableProperty] private int _count;
}

public sealed partial class PickerItem : ObservableObject
{
    public PickerItem(string processName, string displayName, bool isPlaying)
    {
        ProcessName = processName;
        DisplayName = displayName;
        IsPlaying = isPlaying;
        Icon = Services.AppIconService.Request(new[] { processName }, i => Icon = i)
               ?? Icons.BrandIcons.Tile(new[] { processName });
    }

    public string ProcessName { get; }
    public string DisplayName { get; }
    public bool IsPlaying { get; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasIcon))] private ImageSource? _icon;
    public bool HasIcon => Icon is not null;
    public string Subtitle => IsPlaying ? $"{ProcessName}.exe · playing sound now" : $"{ProcessName}.exe";
    public string Initial => DisplayName.Length > 0 ? char.ToUpperInvariant(DisplayName[0]).ToString() : "?";
}

internal static class Theme
{
    public static Brush Brush(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}
