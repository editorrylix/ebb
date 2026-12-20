using Microsoft.Win32;

namespace Earshot.App.Services;

/// <summary>Starts Ebb with Windows (current user only, no admin needed).</summary>
public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Ebb";
    private const string LegacyValueName = "Earshot"; // the app's name before Ebb

    /// <summary>
    /// At launch: points the entry at this exe (it may have moved or been renamed) and drops the
    /// entry from before the rename.
    /// </summary>
    public static void Sync(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            bool legacy = key.GetValue(LegacyValueName) is not null;
            if (!enabled && !legacy) return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return; }
        SetEnabled(enabled);
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            if (enabled)
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --minimized");
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
