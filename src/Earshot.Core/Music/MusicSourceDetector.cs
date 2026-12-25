using Earshot.Core.Engine;
using Earshot.Core.Settings;

namespace Earshot.Core.Music;

public static class MusicSourceDetector
{
    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "zen",
    };

    // Video apps also show up in "now playing"; auto-ducking them would lower films and shows.
    private static readonly HashSet<string> VideoProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "mpv", "mpc-hc", "mpc-hc64", "mpc-be64", "PotPlayerMini", "PotPlayerMini64", "wmplayer", "Video.UI",
        "Netflix", "PrimeVideo", "Plex", "Plex HTPC", "stremio", "kodi", "obs64",
    };

    public static bool IsAutoMediaSourceAllowed(string? processName, AppSettings settings, IReadOnlySet<string> shellProcesses)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string name = processName.Trim();
        if (shellProcesses.Contains(name) || BrowserProcesses.Contains(name) || VideoProcesses.Contains(name)) return false;
        if (settings.MusicSources.Any(s => string.Equals(s.ProcessName, name, StringComparison.OrdinalIgnoreCase))) return false;
        if (settings.IsCallApp(name)) return false;
        if (settings.Games.Any(g => g.Matches(name))) return false;
        if (settings.RuleFor(name) == AppRule.Never) return false;
        return true;
    }

    public static HashSet<string> BlockedAutoProcesses(AppSettings settings, IReadOnlySet<string> shellProcesses)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        blocked.UnionWith(shellProcesses);
        blocked.UnionWith(BrowserProcesses);
        blocked.UnionWith(VideoProcesses);
        blocked.UnionWith(settings.MusicSources.Select(s => s.ProcessName));
        blocked.UnionWith(settings.CallApps);
        foreach (var game in settings.Games) blocked.UnionWith(game.Executables);
        return blocked;
    }

    public static bool MatchesSessionProcess(int processId, string processName, IReadOnlyDictionary<int, ProcessEntry> processes,
        IReadOnlySet<string> autoMediaSources, IReadOnlySet<string> blockedProcesses)
    {
        if (autoMediaSources.Count == 0 || blockedProcesses.Contains(processName)) return false;
        int pid = processId;
        for (int depth = 0; depth < 16 && processes.TryGetValue(pid, out var entry); depth++)
        {
            if (blockedProcesses.Contains(entry.Name)) return false;
            if (autoMediaSources.Contains(entry.Name)) return true;
            if (entry.ParentId == 0 || entry.ParentId == pid) return false;
            pid = entry.ParentId;
        }
        return false;
    }
}
