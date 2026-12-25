using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Earshot.App.Services;

/// <summary>
/// Windows' own "communications" ducking turns everything (games included) down by 80% whenever a
/// voice app opens a call stream. It's the most common complaint about game audio on Windows and
/// it fights Ebb, so Ebb detects it and offers to switch it off.
/// </summary>
public static class WindowsDucking
{
    private const string KeyPath = @"Software\Microsoft\Multimedia\Audio";
    private const string ValueName = "UserDuckingPreference";

    /// <summary>0 = mute other sounds, 1 = reduce by 80% (the default), 2 = reduce by 50%, 3 = do nothing.</summary>
    public static int Preference
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
                return key?.GetValue(ValueName) is int v ? v : 1;
            }
            catch
            {
                return 3;
            }
        }
    }

    public static bool IsActive => Preference != 3;

    public static string Describe() => Preference switch
    {
        0 => "mutes every other sound",
        2 => "lowers every other sound by 50%",
        _ => "lowers every other sound by 80%",
    };

    /// <summary>Sets Windows to "Do nothing" during calls (Sound settings → Communications).</summary>
    public static bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue(ValueName, 3, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record GameSuggestion(string ProcessName, string DisplayName);

/// <summary>
/// Spots a game that isn't in the library: a full-screen foreground app that isn't a browser,
/// player, launcher or other everyday app.
/// </summary>
public static class GameSuggester
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "Earshot", "Ebb", "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "zen",
        "vlc", "mpc-hc", "mpc-hc64", "mpv", "PotPlayerMini64", "wmplayer", "Microsoft.Media.Player", "Video.UI", "Netflix",
        "Spotify", "AppleMusic", "iTunes", "TIDAL", "Deezer", "sonora", "soloist", "Code", "devenv", "rider64", "idea64", "WindowsTerminal",
        "Teams", "ms-teams", "Discord", "Slack", "Zoom", "obs64", "POWERPNT", "WINWORD", "EXCEL", "Acrobat", "AcroRd32",
        "ApplicationFrameHost", "SearchHost", "SearchApp", "ShellExperienceHost", "StartMenuExperienceHost", "LockApp",
        "TextInputHost", "Photos", "Microsoft.Photos", "msedgewebview2", "steam", "steamwebhelper", "EpicGamesLauncher",
        "Battle.net", "RiotClientServices", "RiotClientUx", "Overwolf", "GalaxyClient", "upc", "EADesktop", "XboxPcApp",
        "GameBar", "Notepad", "mstsc", "vmconnect", "Figma", "Photoshop", "Resolve", "Premiere Pro", "Blender",
    };

    /// <summary>Cheap enough for the UI thread: most probes stop here.</summary>
    public static bool ForegroundIsFullScreen() => GetForegroundWindow() is var h && h != IntPtr.Zero && IsFullScreen(h);

    public static GameSuggestion? Probe(IReadOnlyCollection<string> known, IReadOnlyCollection<string> ignored)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsFullScreen(hwnd)) return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return null;

        // The name comes from the cached scanner: Process.ProcessName would take a full system
        // snapshot every time, and this runs every few seconds while a game is in front.
        string? name = null;
        foreach (var p in Earshot.Core.Engine.ProcessScanner.Snapshot())
            if (p.ProcessId == pid) { name = p.Name; break; }
        if (name is null || NotGames.Contains(name)) return null;
        if (known.Contains(name, StringComparer.OrdinalIgnoreCase) || ignored.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;

        try
        {
            using var process = Process.GetProcessById((int)pid);

            string display = name;
            try
            {
                var info = process.MainModule?.FileVersionInfo;
                var candidate = info?.ProductName is { Length: > 1 } p ? p : info?.FileDescription;
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.Length <= 40) display = candidate.Trim();
            }
            catch (Exception)
            {
                // Elevated or protected games refuse module access; the process name is fine.
            }
            return new GameSuggestion(name, display);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsFullScreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return false;
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;
        var m = info.rcMonitor;
        return rect.Left <= m.Left && rect.Top <= m.Top && rect.Right >= m.Right && rect.Bottom >= m.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
