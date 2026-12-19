using System.Diagnostics;
using Earshot.Core.Settings;

namespace Earshot.Core.Engine;

public sealed record DetectedGame(int ProcessId, string ProcessName, GameEntry Game);

/// <summary>Finds a running game by matching process names against the game library.</summary>
public static class GameDetector
{
    public static DetectedGame? Find(IReadOnlyList<GameEntry> games, int preferredProcessId = 0)
    {
        var enabled = games.Where(g => g.Enabled && g.Executables.Count > 0).ToList();
        if (enabled.Count == 0) return null;

        DetectedGame? found = null;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (found is not null && found.ProcessId == preferredProcessId) continue;

                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { continue; }

                foreach (var game in enabled)
                {
                    if (!game.Matches(name)) continue;
                    // Stick with the game we are already capturing if it's still running.
                    if (found is null || process.Id == preferredProcessId)
                        found = new DetectedGame(process.Id, name, game);
                    break;
                }
            }
        }
        return found;
    }

    /// <summary>Ids of the library games that are running right now.</summary>
    public static HashSet<string> RunningGameIds(IReadOnlyList<GameEntry> games)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try { names.Add(process.ProcessName); }
                catch (InvalidOperationException) { }
            }
        }
        return games.Where(g => g.Executables.Any(names.Contains)).Select(g => g.Id).ToHashSet();
    }
}
