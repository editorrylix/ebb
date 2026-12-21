using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Earshot.App.Services;

/// <summary>
/// Real icons for games and music apps, taken from their own executables.
/// </summary>
/// <remarks>
/// Lookups run on one background thread and are cached twice: in memory for the session and as
/// PNGs on disk, so each app's icon is extracted once, ever. The executable is found from a
/// running process first, then from the App Paths and Uninstall registry keys (which cover
/// Steam, Epic, Battle.net and ordinary installers). An app that can't be found yet is retried
/// later, for example once the game is running.
/// </remarks>
public static class AppIconService
{
    private const int Size = 64;
    private static readonly ConcurrentDictionary<string, ImageSource> Memory = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> Misses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly BlockingCollection<(string[] Names, Action<ImageSource> Done, Action? Missing)> Queue = new();
    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Earshot", "icons");
    private static Thread? _worker;
    private static Dictionary<string, string>? _installed;

    /// <summary>
    /// Finds an icon for the first of <paramref name="processNames"/> that has one and hands it to
    /// <paramref name="onReady"/> on the UI thread (or calls <paramref name="onMissing"/> there if none has one).
    /// Returns the icon at once when it's in memory.
    /// </summary>
    public static ImageSource? Request(IReadOnlyList<string> processNames, Action<ImageSource> onReady, Action? onMissing = null)
    {
        foreach (var name in processNames)
            if (Memory.TryGetValue(name, out var hit)) return hit;
        if (processNames.Count == 0) return null;
        EnsureWorker();
        Queue.Add((processNames.ToArray(), onReady, onMissing));
        return null;
    }

    private static void EnsureWorker()
    {
        if (_worker is not null) return;
        lock (Queue)
        {
            if (_worker is not null) return;
            _worker = new Thread(Work) { IsBackground = true, Name = "Ebb icons", Priority = ThreadPriority.BelowNormal };
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }
    }

    private static void Work()
    {
        foreach (var (names, done, missing) in Queue.GetConsumingEnumerable())
        {
            ImageSource? icon = null;
            foreach (var name in names)
            {
                try { icon = Resolve(name); }
                catch (Exception ex) { Debug.WriteLine($"icon {name}: {ex.Message}"); }
                if (icon is not null) break;
            }
            if (icon is null)
            {
                if (missing is not null) Application.Current?.Dispatcher.BeginInvoke(missing);
                continue;
            }
            var app = Application.Current;
            app?.Dispatcher.BeginInvoke(() => done(icon));
        }
    }

    private static ImageSource? Resolve(string name)
    {
        if (Memory.TryGetValue(name, out var hit)) return hit;
        if (Misses.TryGetValue(name, out var missedAt) && DateTime.UtcNow - missedAt < TimeSpan.FromSeconds(45)) return null;

        string cached = Path.Combine(CacheDir, Sanitize(name) + ".png");
        if (File.Exists(cached))
        {
            var fromDisk = LoadPng(cached);
            if (fromDisk is not null) return Memory[name] = fromDisk;
        }

        string? exe = FindRunning(name) ?? FindInstalled(name);
        var icon = exe is null ? null : Extract(exe);
        if (icon is null)
        {
            Misses[name] = DateTime.UtcNow;
            return null;
        }
        Misses.TryRemove(name, out _);
        SavePng(icon, cached);
        return Memory[name] = icon;
    }

    // ------------------------------------------------------------------ finding the executable

    private static string? FindRunning(string name)
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName(name); }
        catch { return null; }
        try
        {
            foreach (var p in processes)
            {
                var path = ImagePath(p.Id);
                if (path is not null) return path;
            }
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
        return null;
    }

    private static string? ImagePath(int pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(handle, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? FindInstalled(string name)
    {
        string exeName = name + ".exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            if (key?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
        }
        _installed ??= ScanUninstallKeys();
        return _installed.TryGetValue(name, out var path) ? path : null;
    }

    /// <summary>Maps executable name to full path for everything the Uninstall keys mention.</summary>
    private static Dictionary<string, string> ScanUninstallKeys()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new (RegistryKey Hive, string Path)[]
        {
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, path) in roots)
        {
            using var root = hive.OpenSubKey(path);
            if (root is null) continue;
            foreach (var sub in root.GetSubKeyNames())
            {
                try
                {
                    using var app = root.OpenSubKey(sub);
                    if (app is null) continue;
                    if (app.GetValue("DisplayIcon") is string icon)
                    {
                        var file = icon.Split(',')[0].Trim().Trim('"');
                        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                            map.TryAdd(Path.GetFileNameWithoutExtension(file), file);
                    }
                    if (app.GetValue("InstallLocation") is string dir && dir.Length > 3 && Directory.Exists(dir))
                    {
                        // Top level only: game folders can be huge.
                        foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                            map.TryAdd(Path.GetFileNameWithoutExtension(exe), exe);
                    }
                }
                catch
                {
                    // An unreadable entry is not worth failing the scan for.
                }
            }
        }
        return map;
    }

    // ------------------------------------------------------------------ extracting and caching

    private static BitmapSource? Extract(string exe)
    {
        var icons = new IntPtr[1];
        var ids = new int[1];
        int got = PrivateExtractIcons(exe, 0, Size, Size, icons, ids, 1, 0);
        if (got <= 0 || icons[0] == IntPtr.Zero) return null;
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(Size, Size));
            source.Freeze();
            return source;
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    private static ImageSource? LoadPng(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static void SavePng(BitmapSource image, string path)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
        catch
        {
            // The cache is a nicety; the icon still shows this session.
        }
    }

    private static string Sanitize(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => bad.Contains(c) ? '_' : char.ToLowerInvariant(c)).ToArray());
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, int count, int flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
