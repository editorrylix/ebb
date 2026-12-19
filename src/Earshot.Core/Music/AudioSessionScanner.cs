using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Earshot.Core.Music;

public sealed record AudioApp(string ProcessName, string DisplayName, bool IsPlaying);

/// <summary>Lists apps that currently have an audio session, i.e. candidates for games or music sources.</summary>
public static class AudioSessionScanner
{
    public static List<AudioApp> GetAudioApps()
    {
        var apps = new Dictionary<string, AudioApp>(StringComparer.OrdinalIgnoreCase);
        int self = Environment.ProcessId;

        // Core Audio objects prefer an MTA thread; callers are usually on the UI (STA) thread.
        var thread = new Thread(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    using (device)
                    {
                        var sessions = device.AudioSessionManager.Sessions;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            try
                            {
                                var session = sessions[i];
                                if (session.IsSystemSoundsSession) continue;
                                int pid = (int)session.GetProcessID;
                                if (pid == 0 || pid == self) continue;

                                using var process = Process.GetProcessById(pid);
                                string name = process.ProcessName;
                                string display = name;
                                try
                                {
                                    var description = process.MainModule?.FileVersionInfo.FileDescription;
                                    if (!string.IsNullOrWhiteSpace(description)) display = description!;
                                }
                                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }

                                bool playing = session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                                if (!apps.TryGetValue(name, out var existing) || (playing && !existing.IsPlaying))
                                    apps[name] = new AudioApp(name, display, playing);
                            }
                            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { }
                        }
                    }
                }
            }
            catch (COMException) { }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join(5000);

        return apps.Values.OrderByDescending(a => a.IsPlaying).ThenBy(a => a.DisplayName).ToList();
    }
}
