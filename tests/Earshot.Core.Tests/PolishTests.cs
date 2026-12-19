using Earshot.Core.Engine;
using Earshot.Core.Settings;

namespace Earshot.Core.Tests;

/// <summary>Settings migration and validation, and game detection from a process snapshot.</summary>
public sealed class PolishTests
{
    [Fact]
    public void OldHiddenIndicator_MigratesToIslandOff()
    {
        var s = new AppSettings { SchemaVersion = 2, ShowIndicator = false, IslandMode = "always" };
        s.MergeDefaults();
        Assert.Equal("off", s.IslandMode);
        Assert.Equal(AppSettings.CurrentSchema, s.SchemaVersion);
    }

    [Fact]
    public void CurrentSchema_KeepsChosenIslandMode()
    {
        var s = new AppSettings { ShowIndicator = false, IslandMode = "always" };
        s.MergeDefaults();
        Assert.Equal("always", s.IslandMode);
    }

    [Theory]
    [InlineData("neon", "sideways", "sometimes")]
    [InlineData("", "", "")]
    public void InvalidAppearanceValues_FallBackToDefaults(string theme, string position, string mode)
    {
        var s = new AppSettings { Theme = theme, IslandPosition = position, IslandMode = mode };
        s.MergeDefaults();
        Assert.Equal("system", s.Theme);
        Assert.Equal("top", s.IslandPosition);
        Assert.Equal("always", s.IslandMode);
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(30, 30)]
    [InlineData(500, 60)]
    public void ClutchDepth_IsClamped(double input, double expected)
    {
        var s = new AppSettings { ClutchDepthDb = input };
        s.MergeDefaults();
        Assert.Equal(expected, s.ClutchDepthDb);
    }

    private static readonly List<GameEntry> Games = new()
    {
        new GameEntry { Id = "a", Name = "Alpha", Executables = new() { "alpha" } },
        new GameEntry { Id = "b", Name = "Bravo", Executables = new() { "bravo", "bravo_dx12" } },
        new GameEntry { Id = "off", Name = "Off", Executables = new() { "offgame" }, Enabled = false },
    };

    [Fact]
    public void Find_MatchesCaseInsensitively_AndPrefersTheCurrentProcess()
    {
        var processes = new List<ProcessEntry> { new(10, "explorer"), new(20, "ALPHA"), new(30, "Bravo_DX12") };

        var first = GameDetector.Find(Games, processes);
        Assert.NotNull(first);
        Assert.Equal(20, first!.ProcessId);

        var preferred = GameDetector.Find(Games, processes, preferredProcessId: 30);
        Assert.Equal("b", preferred!.Game.Id);
        Assert.Equal(30, preferred.ProcessId);
    }

    [Fact]
    public void Find_IgnoresDisabledGames_AndReturnsNullWhenNothingRuns()
    {
        Assert.Null(GameDetector.Find(Games, new List<ProcessEntry> { new(5, "offgame"), new(6, "notepad") }));
        Assert.Null(GameDetector.Find(Games, new List<ProcessEntry>()));
    }

    [Fact]
    public void RunningGameIds_ListsEveryRunningGame()
    {
        var ids = GameDetector.RunningGameIds(Games, new List<ProcessEntry> { new(1, "alpha"), new(2, "bravo"), new(3, "x") });
        Assert.Equal(new HashSet<string> { "a", "b" }, ids);
    }

    [Fact]
    public void ProcessScanner_SeesThisProcess()
    {
        var self = System.Diagnostics.Process.GetCurrentProcess();
        var snapshot = ProcessScanner.Snapshot();
        Assert.Contains(snapshot, p => p.ProcessId == self.Id);
        Assert.DoesNotContain(snapshot, p => p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }
}
