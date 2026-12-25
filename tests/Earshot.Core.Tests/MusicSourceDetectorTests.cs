using Earshot.Core.Engine;
using Earshot.Core.Music;
using Earshot.Core.Settings;

namespace Earshot.Core.Tests;

public sealed class MusicSourceDetectorTests
{
    private static readonly HashSet<string> Shell = new(StringComparer.OrdinalIgnoreCase) { "explorer", "Ebb" };

    [Fact]
    public void MatchesChildAudioProcessToPlayingMediaParent()
    {
        var processes = new Dictionary<int, ProcessEntry>
        {
            [1] = new(1, "explorer", 0),
            [10] = new(10, "sonora", 1),
            [11] = new(11, "soloist", 10),
        };
        var auto = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sonora" };
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer" };

        Assert.True(MusicSourceDetector.MatchesSessionProcess(11, "soloist", processes, auto, blocked));
    }

    [Fact]
    public void DoesNotMatchUnrelatedProcessOrBlockedSession()
    {
        var processes = new Dictionary<int, ProcessEntry>
        {
            [1] = new(1, "explorer", 0),
            [10] = new(10, "sonora", 1),
            [11] = new(11, "soloist", 10),
            [12] = new(12, "other", 1),
        };
        var auto = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sonora" };
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer" };

        Assert.False(MusicSourceDetector.MatchesSessionProcess(12, "other", processes, auto, blocked));
        blocked.Add("soloist");
        Assert.False(MusicSourceDetector.MatchesSessionProcess(11, "soloist", processes, auto, blocked));
    }

    [Fact]
    public void AutoSourceAllowsUnknownMusicAppButRejectsPriorityAppsAndDisabledSources()
    {
        var settings = new AppSettings();
        settings.MusicSources.First(s => s.ProcessName == "Spotify").Enabled = false;

        Assert.True(MusicSourceDetector.IsAutoMediaSourceAllowed("newmusic", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("sonora", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("soloist", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("Spotify", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("chrome", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("Discord", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("cs2", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("explorer", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("mpv", settings, Shell));
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("Netflix", settings, Shell));
    }

    [Fact]
    public void NeverRuleAndBlockedListIncludeConfiguredApps()
    {
        var settings = new AppSettings();
        settings.AppRules.Add(new AppRule { ProcessName = "newmusic", Mode = AppRule.Never });
        Assert.False(MusicSourceDetector.IsAutoMediaSourceAllowed("newmusic", settings, Shell));

        var blocked = MusicSourceDetector.BlockedAutoProcesses(settings, Shell);
        Assert.Contains("sonora", blocked);
        Assert.Contains("soloist", blocked);
        Assert.Contains("Spotify", blocked);
        Assert.Contains("Discord", blocked);
        Assert.Contains("cs2", blocked);
        Assert.Contains("chrome", blocked);
        Assert.Contains("explorer", blocked);
        Assert.Contains("PotPlayerMini64", blocked);
    }
}
