using System.Diagnostics;
using Earshot.Core.Engine;
using Xunit;

public class ProcessScannerTests
{
    [Fact]
    public void Snapshot_finds_this_process_with_its_name_and_parent()
    {
        using var self = Process.GetCurrentProcess();
        var list = ProcessScanner.Snapshot();
        var me = Assert.Single(list, p => p.ProcessId == self.Id);
        Assert.Equal(self.ProcessName, me.Name, ignoreCase: true);
        Assert.NotEqual(0, me.ParentId);
    }

    [Fact]
    public void Snapshot_matches_the_full_process_list()
    {
        var first = ProcessScanner.Snapshot();
        var second = ProcessScanner.Snapshot(); // served from the cache
        var all = Process.GetProcesses().Select(p => p.Id).ToHashSet();
        // Processes come and go between calls; nearly all should agree.
        Assert.True(second.Count(p => all.Contains(p.ProcessId)) >= all.Count * 0.9);
        Assert.Contains(second, p => p.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("System", StringComparison.OrdinalIgnoreCase));
        Assert.True(first.Count > 10);
    }
}
