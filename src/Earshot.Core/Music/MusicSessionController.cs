using System.Diagnostics;
using System.Runtime.InteropServices;
using Earshot.Core.Engine;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Earshot.Core.Music;

/// <summary>Information about a music app session being managed.</summary>
public readonly record struct MusicSessionInfo(string ProcessName, int ProcessId, float BaselineVolume, float CurrentVolume);

/// <summary>
/// Owns a control thread that finds music app sessions in the Windows volume mixer, applies the
/// ducking gain to them (relative to the volume the user chose) and measures how loud the music is.
/// Only the mixer volume of those apps changes; the in-app volume sliders and every other app stay
/// as they are.
/// </summary>
public sealed class MusicSessionController : IDisposable
{
    /// <summary>Called once per control tick with (now, dt) in seconds. Returns the gain to apply (0..1).</summary>
    public delegate double GainProvider(double now, double dt);

    // New sessions and devices arrive as notifications; the slow rescan is only a safety net.
    private const double RefreshIntervalSeconds = 30.0;
    private const int TickMilliseconds = 15;
    private const int IdleTickMilliseconds = 60;
    private const int EmptyTickMilliseconds = 1000; // no music app open: a duck request or new session wakes us anyway
    private const double IdleAfterSeconds = 1.0;
    private const double HeardDb = -60;
    private const float UserChangeThreshold = 0.015f;
    private const double MeterFallDbPerSecond = 15;

    private readonly VolumeJournal _journal;
    private readonly GainProvider _gainProvider;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Dictionary<string, TrackedSession> _sessions = new();
    private readonly Dictionary<string, MMDevice> _devices = new();
    private readonly Dictionary<uint, string?> _processNames = new();
    private Dictionary<string, float> _pendingRestore;
    private volatile HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<string> _autoMediaSources = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<string> _blockedAutoProcesses = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _sourcesChanged = true;
    private volatile bool _stopping;
    private double _musicLevelDb = -120;
    private double _appliedGain = 1;
    private bool _journalWritten;
    private bool _baselinesDirty;
    private MusicSessionInfo[] _snapshot = Array.Empty<MusicSessionInfo>();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastHeard = double.NegativeInfinity;

    public MusicSessionController(VolumeJournal journal, GainProvider gainProvider)
    {
        _journal = journal;
        _gainProvider = gainProvider;
        _pendingRestore = journal.Read();
        _thread = new Thread(Run) { IsBackground = true, Name = "Ebb music control" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Loudness of the music as the user set it (ignoring Ebb's ducking), in dBFS.</summary>
    public double MusicLevelDb => Volatile.Read(ref _musicLevelDb);

    /// <summary>The gain most recently applied to the music sessions.</summary>
    public double AppliedGain => Volatile.Read(ref _appliedGain);

    /// <summary>The sessions currently being managed.</summary>
    public IReadOnlyList<MusicSessionInfo> Sessions => Volatile.Read(ref _snapshot);

    /// <summary>True while music has been audible within the last <paramref name="seconds"/>.</summary>
    public bool HeardWithin(double seconds) => _clock.Elapsed.TotalSeconds - Volatile.Read(ref _lastHeard) <= seconds;

    /// <summary>Raised on the control thread when music becomes audible after a quiet spell.</summary>
    public event EventHandler? MusicStarted;

    /// <summary>Raised on the control thread when something fails in a way the user should hear about.</summary>
    public event EventHandler<Exception>? Error;

    public void Start() => _thread.Start();

    private DeviceWatcher? _deviceWatcher;

    /// <summary>Called from Windows' notification threads: rescan on the control thread soon.</summary>
    private void Rescan()
    {
        _sourcesChanged = true;
        _wake.Set();
    }

    private sealed class DeviceWatcher(Action changed) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => changed();
        public void OnDeviceAdded(string pwstrDeviceId) => changed();
        public void OnDeviceRemoved(string deviceId) => changed();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => changed();
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    /// <summary>Makes the control thread tick right away (call when a duck is requested).</summary>
    public void Wake() => _wake.Set();

    /// <summary>Sets which process names count as music sources. Thread-safe.</summary>
    public void SetSources(IEnumerable<string> processNames)
    {
        _sources = new HashSet<string>(processNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        _sourcesChanged = true;
        _wake.Set();
    }

    public void SetAutoMediaSources(IEnumerable<string> mediaProcessNames, IEnumerable<string> blockedProcessNames)
    {
        _autoMediaSources = new HashSet<string>(mediaProcessNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        _blockedAutoProcesses = new HashSet<string>(blockedProcessNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        _sourcesChanged = true;
        _wake.Set();
    }

    private void Run()
    {
        var clock = _clock;
        double lastTick = 0;
        double lastRefresh = double.NegativeInfinity;
        double lastActive = 0;
        MMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = new MMDeviceEnumerator();
            enumerator.RegisterEndpointNotificationCallback(_deviceWatcher = new DeviceWatcher(Rescan));
            while (!_stopping)
            {
                double now = clock.Elapsed.TotalSeconds;
                double dt = now - lastTick;
                lastTick = now;

                if (_sourcesChanged || now - lastRefresh >= RefreshIntervalSeconds)
                {
                    _sourcesChanged = false;
                    lastRefresh = now;
                    SafeRefresh(enumerator);
                }

                double gain = Math.Clamp(_gainProvider(now, dt), 0, 1);
                Apply(gain);
                Measure(gain, dt);
                UpdateJournal(gain);
                Volatile.Write(ref _appliedGain, gain);

                // Tick fast while the music is moving; relax when everything is at rest. A duck
                // request wakes the thread immediately, so the attack is never delayed.
                if (gain < 0.9999) lastActive = now;
                _wake.WaitOne(_sessions.Count == 0 && gain >= 0.9999 ? EmptyTickMilliseconds
                    : now - lastActive > IdleAfterSeconds ? IdleTickMilliseconds : TickMilliseconds);
            }
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex);
        }
        finally
        {
            RestoreAll();
            foreach (var device in _devices.Values) device.Dispose();
            _devices.Clear();
            if (_deviceWatcher is not null) try { enumerator?.UnregisterEndpointNotificationCallback(_deviceWatcher); } catch (COMException) { }
            enumerator?.Dispose();
        }
    }

    private void SafeRefresh(MMDeviceEnumerator enumerator)
    {
        try
        {
            Refresh(enumerator);
        }
        catch (COMException)
        {
            // Devices come and go (headset unplugged etc.); try again next refresh.
        }
    }

    private void Refresh(MMDeviceEnumerator enumerator)
    {
        var sources = _sources;
        var autoSources = _autoMediaSources;
        var blockedAuto = _blockedAutoProcesses;
        Dictionary<int, ProcessEntry>? processTree = null;
        if (autoSources.Count > 0)
        {
            processTree = new Dictionary<int, ProcessEntry>();
            foreach (var entry in ProcessScanner.Snapshot()) processTree[entry.ProcessId] = entry;
        }
        var liveDevices = new HashSet<string>();

        foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            string id = endpoint.ID;
            liveDevices.Add(id);
            if (!_devices.TryGetValue(id, out var device))
            {
                _devices[id] = device = endpoint;
                device.AudioSessionManager.OnSessionCreated += (_, _) => Rescan();
            }
            else
            {
                endpoint.Dispose();
            }

            var manager = device.AudioSessionManager;
            manager.RefreshSessions();
            var collection = manager.Sessions;
            for (int i = 0; i < collection.Count; i++)
            {
                AudioSessionControl session;
                try { session = collection[i]; }
                catch (COMException) { continue; }

                try
                {
                    if (session.IsSystemSoundsSession || session.State == AudioSessionState.AudioSessionStateExpired)
                        continue;

                    string key = id + "|" + session.GetSessionInstanceIdentifier;
                    if (_sessions.TryGetValue(key, out var existing))
                    {
                        existing.Seen = true;
                        continue;
                    }

                    uint pid = session.GetProcessID;
                    string? name = GetProcessName(pid);
                    if (name is null) continue;
                    bool managed = sources.Contains(name)
                        || (processTree is not null && MusicSourceDetector.MatchesSessionProcess((int)pid, name, processTree, autoSources, blockedAuto));
                    if (!managed) continue;

                    float volume = session.SimpleAudioVolume.Volume;
                    if (_pendingRestore.Remove(name, out float restore))
                    {
                        // Ebb was closed mid-duck last time: put the user's volume back.
                        volume = Math.Clamp(restore, 0, 1);
                        session.SimpleAudioVolume.Volume = volume;
                        WriteJournal(includeSessions: _journalWritten);
                    }

                    _sessions[key] = new TrackedSession(session, name, (int)pid, volume) { Seen = true };
                }
                catch (COMException)
                {
                }
            }
        }

        // Drop sessions that vanished or whose app is no longer a music source.
        foreach (var (key, tracked) in _sessions.ToArray())
        {
            bool deviceGone = !liveDevices.Contains(key[..key.IndexOf('|')]);
            bool managed = sources.Contains(tracked.ProcessName)
                || (processTree is not null && MusicSourceDetector.MatchesSessionProcess(tracked.ProcessId, tracked.ProcessName, processTree, autoSources, blockedAuto));
            if (deviceGone || !tracked.Seen || !managed)
            {
                if (!deviceGone) tracked.TryRestore();
                _sessions.Remove(key);
                _baselinesDirty = true;
            }
            tracked.Seen = false;
        }

        foreach (var id in _devices.Keys.Where(k => !liveDevices.Contains(k)).ToList())
        {
            _devices[id].Dispose();
            _devices.Remove(id);
        }

        if (_processNames.Count > 512) _processNames.Clear();
        PublishSnapshot();
    }

    private void Apply(double gain)
    {
        List<string>? dead = null;
        foreach (var (key, s) in _sessions)
        {
            try
            {
                float current = s.Volume.Volume;
                if (Math.Abs(current - s.LastSet) > UserChangeThreshold)
                {
                    // The user (or the app) changed the volume: that becomes the new baseline.
                    s.Baseline = Math.Clamp(current / (float)Math.Max(_appliedGain, 0.05), 0f, 1f);
                    _baselinesDirty = true;
                }

                float desired = Math.Clamp(s.Baseline * (float)gain, 0f, 1f);
                if (Math.Abs(desired - current) > 0.0005f) s.Volume.Volume = desired;
                s.LastSet = desired;
            }
            catch (COMException)
            {
                (dead ??= new()).Add(key);
            }
        }

        if (dead is not null)
        {
            foreach (var key in dead) _sessions.Remove(key);
            PublishSnapshot();
        }
    }

    private void Measure(double gain, double dt)
    {
        float peak = 0;
        foreach (var s in _sessions.Values)
        {
            try
            {
                float p = s.Meter.MasterPeakValue;
                if (p > peak) peak = p;
            }
            catch (COMException) { }
        }

        double level = peak > 1e-6 ? 20 * Math.Log10(peak) : -120;
        if (peak > 1e-6 && gain > 1e-3) level -= 20 * Math.Log10(gain); // undo our own ducking

        if (level > HeardDb)
        {
            double t = _clock.Elapsed.TotalSeconds;
            bool wasQuiet = t - _lastHeard > 5;
            Volatile.Write(ref _lastHeard, t);
            if (wasQuiet) MusicStarted?.Invoke(this, EventArgs.Empty);
        }

        double previous = _musicLevelDb;
        double next = level > previous ? level : Math.Max(level, previous - MeterFallDbPerSecond * dt);
        Volatile.Write(ref _musicLevelDb, Math.Max(-120, next));
    }

    private void UpdateJournal(double gain)
    {
        bool ducked = gain < 0.995;
        if (ducked && (!_journalWritten || _baselinesDirty))
        {
            WriteJournal(includeSessions: true);
            _journalWritten = true;
            _baselinesDirty = false;
            PublishSnapshot();
        }
        else if (!ducked && _journalWritten && gain >= 0.9999)
        {
            WriteJournal(includeSessions: false);
            _journalWritten = false;
        }
    }

    /// <summary>
    /// Persists the volumes to restore: current sessions (while ducked) plus any entries from a
    /// previous run whose app hasn't shown up yet.
    /// </summary>
    private void WriteJournal(bool includeSessions)
    {
        var map = new Dictionary<string, float>(_pendingRestore, StringComparer.OrdinalIgnoreCase);
        if (includeSessions)
            foreach (var s in _sessions.Values) map[s.ProcessName] = s.Baseline;

        if (map.Count == 0) _journal.Delete();
        else _journal.Write(map);
    }

    private void RestoreAll()
    {
        foreach (var s in _sessions.Values) s.TryRestore();
        _sessions.Clear();
        WriteJournal(includeSessions: false);
        _journalWritten = false;
        Volatile.Write(ref _appliedGain, 1.0);
        PublishSnapshot();
    }

    private void PublishSnapshot()
    {
        var list = new List<MusicSessionInfo>(_sessions.Count);
        foreach (var s in _sessions.Values)
            list.Add(new MusicSessionInfo(s.ProcessName, s.ProcessId, s.Baseline, s.LastSet));
        Volatile.Write(ref _snapshot, list.ToArray());
    }

    private string? GetProcessName(uint pid)
    {
        if (pid == 0) return null;
        if (_processNames.TryGetValue(pid, out var cached)) return cached;
        string? name = null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            name = process.ProcessName;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        _processNames[pid] = name;
        return name;
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(2000);
        _wake.Dispose();
    }

    private sealed class TrackedSession
    {
        public TrackedSession(AudioSessionControl control, string processName, int processId, float volume)
        {
            Control = control;
            Volume = control.SimpleAudioVolume;
            Meter = control.AudioMeterInformation;
            ProcessName = processName;
            ProcessId = processId;
            Baseline = volume;
            LastSet = volume;
        }

        public AudioSessionControl Control { get; }
        public SimpleAudioVolume Volume { get; }
        public AudioMeterInformation Meter { get; }
        public string ProcessName { get; }
        public int ProcessId { get; }
        public float Baseline { get; set; }
        public float LastSet { get; set; }
        public bool Seen { get; set; }

        public void TryRestore()
        {
            try { Volume.Volume = Baseline; }
            catch (COMException) { }
        }
    }
}
