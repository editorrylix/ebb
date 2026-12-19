using Earshot.Core.Settings;

namespace Earshot.Core.Engine;

public sealed record DetectedGame(int ProcessId, string ProcessName, GameEntry Game);

/// <summary>Finds running games by matching process names against the game library.</summary>
public static class GameDetector
{
    public static DetectedGame? Find(IReadOnlyList<GameEntry> games, int preferredProcessId = 0) =>
        Find(games, ProcessScanner.Snapshot(), preferredProcessId);

    /// <summary>Picks the game to listen to from a process snapshot, sticking with the current one if it still runs.</summary>
    public static DetectedGame? Find(IReadOnlyList<GameEntry> games, IReadOnlyList<ProcessEntry> processes, int preferredProcessId = 0)
    {
        DetectedGame? found = null;
        foreach (var process in processes)
        {
            foreach (var game in games)
            {
                if (!game.Enabled || game.Executables.Count == 0 || !game.Matches(process.Name)) continue;
                if (process.ProcessId == preferredProcessId) return new DetectedGame(process.ProcessId, process.Name, game);
                found ??= new DetectedGame(process.ProcessId, process.Name, game);
                break;
            }
        }
        return found;
    }

    /// <summary>Ids of the library games that are running right now.</summary>
    public static HashSet<string> RunningGameIds(IReadOnlyList<GameEntry> games) =>
        RunningGameIds(games, ProcessScanner.Snapshot());

    public static HashSet<string> RunningGameIds(IReadOnlyList<GameEntry> games, IReadOnlyList<ProcessEntry> processes)
    {
        var names = new HashSet<string>(processes.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        return games.Where(g => g.Executables.Any(names.Contains)).Select(g => g.Id).ToHashSet();
    }
}
