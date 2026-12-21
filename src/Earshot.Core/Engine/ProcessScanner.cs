using System.Runtime.InteropServices;

namespace Earshot.Core.Engine;

public readonly record struct ProcessEntry(int ProcessId, string Name, int ParentId = 0);

/// <summary>
/// Lists running processes cheaply enough to run every couple of seconds forever. Process ids come
/// from <c>EnumProcesses</c> (tens of microseconds); a name and parent are looked up only for ids not
/// seen before and then cached. A full Toolhelp snapshot (tens of milliseconds on a busy machine) is
/// taken only when a new process can't be opened, which is rare: protected system processes are
/// learnt once at start, after that only an anti-cheat service or similar starting needs one.
/// </summary>
public static class ProcessScanner
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, ProcessEntry> Known = new();
    private static int[] _ids = new int[1024];
    private static long _relearnAt;
    // A relearn costs ~45 ms; an exited pid is dropped at once, so this only guards against an id reused
    // within one 2 s tick. shortcut: no creation-time check; add one if a stale name ever shows up.
    private const long RelearnMilliseconds = 600_000;

    public static List<ProcessEntry> Snapshot()
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (now >= _relearnAt)
            {
                Known.Clear();
                _relearnAt = now + RelearnMilliseconds;
            }
            int count;
            while (true)
            {
                if (!EnumProcesses(_ids, _ids.Length * sizeof(int), out int bytes)) return Toolhelp();
                count = bytes / sizeof(int);
                if (count < _ids.Length) break;
                _ids = new int[_ids.Length * 2]; // full buffer: there may be more
            }

            var live = new HashSet<int>(count);
            bool unknown = false;
            for (int i = 0; i < count; i++)
            {
                int pid = _ids[i];
                if (pid == 0) continue;
                live.Add(pid);
                if (Known.ContainsKey(pid)) continue;
                if (Query(pid) is { } entry) Known[pid] = entry;
                else unknown = true;
            }
            if (unknown)
                foreach (var entry in Toolhelp())
                    if (live.Contains(entry.ProcessId)) Known[entry.ProcessId] = entry;

            var result = new List<ProcessEntry>(live.Count);
            List<int>? gone = null;
            foreach (var (pid, entry) in Known)
            {
                if (live.Contains(pid)) result.Add(entry);
                else (gone ??= new()).Add(pid);
            }
            if (gone is not null) foreach (int pid in gone) Known.Remove(pid);
            return result;
        }
    }

    /// <summary>Name and parent of one process, or null if it can't be opened.</summary>
    private static ProcessEntry? Query(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new char[1024];
            int length = path.Length;
            if (!QueryFullProcessImageNameW(handle, 0, path, ref length)) return null;
            var full = new string(path, 0, length);
            string exe = full[(full.LastIndexOf('\\') + 1)..];
            int parent = 0;
            if (NtQueryInformationProcess(handle, 0, out var info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0)
                parent = (int)info.InheritedFromUniqueProcessId;
            return new ProcessEntry(pid, TrimExe(exe), parent);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // Process names are compared without ".exe", like Process.ProcessName.
    private static string TrimExe(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;

    /// <summary>Every process in one Toolhelp snapshot: complete, but costly.</summary>
    private static List<ProcessEntry> Toolhelp()
    {
        var result = new List<ProcessEntry>(256);
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == InvalidHandle) return result;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) return result;
            do
            {
                if (entry.th32ProcessID == 0) continue;
                result.Add(new ProcessEntry((int)entry.th32ProcessID, TrimExe(entry.szExeFile), (int)entry.th32ParentProcessID));
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }

    /// <summary>
    /// The top process of an app named <paramref name="name"/>: the one whose parent has a different
    /// name (Discord, Chrome and friends run many processes; audio usually plays in a child).
    /// </summary>
    public static ProcessEntry? Root(IReadOnlyList<ProcessEntry> processes, string name)
    {
        var byId = new Dictionary<int, ProcessEntry>();
        foreach (var p in processes) byId[p.ProcessId] = p;
        foreach (var p in processes)
        {
            if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (!byId.TryGetValue(p.ParentId, out var parent) || !string.Equals(parent.Name, name, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcesses([Out] int[] processIds, int size, out int bytesReturned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, [Out] char[] name, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, out PROCESS_BASIC_INFORMATION info, int size, out int returned);
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
