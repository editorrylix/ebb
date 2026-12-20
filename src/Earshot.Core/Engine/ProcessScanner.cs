using System.Runtime.InteropServices;

namespace Earshot.Core.Engine;

public readonly record struct ProcessEntry(int ProcessId, string Name, int ParentId = 0);

/// <summary>
/// Lists running processes with one Toolhelp snapshot. Unlike <c>Process.GetProcesses</c> this
/// opens no process handles and allocates one string per process, so it is cheap enough to run
/// every couple of seconds forever.
/// </summary>
public static class ProcessScanner
{
    public static List<ProcessEntry> Snapshot()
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
                string exe = entry.szExeFile;
                // Process names are compared without ".exe", like Process.ProcessName.
                string name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
                result.Add(new ProcessEntry((int)entry.th32ProcessID, name, (int)entry.th32ParentProcessID));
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
