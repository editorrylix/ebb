using System.Diagnostics;
using Earshot.Core.Analysis;
using Earshot.Core.Capture;
using Earshot.Core.Ducking;
using Earshot.Core.Music;
using Earshot.Core.Settings;
using NAudio.Wave;

namespace Earshot.Core.Engine;

public enum EngineState
{
    Starting,
    Disabled,
    WaitingForGame,
    Listening,
    Unsupported,
    Error,
}

/// <summary>What currently has priority over the music.</summary>
public enum EngineMode
{
    Idle,
    /// <summary>A recognised game: cue-aware ducking.</summary>
    Game,
    /// <summary>The app in front: the music steps back while it plays sound.</summary>
    Focus,
}

/// <summary>
/// Engine state. <see cref="GameName"/> is the display name of whatever has priority (a game or the
/// app in front); <see cref="Mode"/> says which. <see cref="CallName"/> is set while a call app is
/// being listened to alongside it.
/// </summary>
public sealed record EngineStatus(
    EngineState State,
    string PresetName,
    string? GameName = null,
    string? ProcessName = null,
    string? Message = null,
    EngineMode Mode = EngineMode.Idle,
    string? CallName = null);

/// <summary>One sample of the live timeline: game level, music level and duck depth.</summary>
public readonly record struct TimelinePoint(double Time, float GameLevelDb, float MusicLevelDb, float DuckDb);

/// <summary>What happened while Ebb listened to one game.</summary>
public sealed record SessionStats(
    string GameName,
    string PresetName,
    DateTime StartedAt,
    TimeSpan Duration,
    int Cues,
    int CuesActedOn,
    double SecondsLowered,
    double DeepestDb,
    int Footsteps,
    int Voices,
    int Utility,
    int Impacts)
{
    /// <summary>Share of the session the music spent lowered, 0..1.</summary>
    public double LoweredFraction => Duration.TotalSeconds > 1 ? Math.Clamp(SecondsLowered / Duration.TotalSeconds, 0, 1) : 0;
}

/// <summary>A cue as the engine judged it.</summary>
public readonly record struct CueEvent(double Time, CueCategory Category, float Confidence, float Importance);

/// <summary>
/// The adaptive audio pipeline: detect the game, capture only its audio, find the cues that
/// matter, and duck the music smoothly in proportion to their importance.
/// </summary>
public sealed class AdaptiveAudioEngine : IDisposable
{
    private const double DetectIntervalSeconds = 2.0;
    // The app in front and call apps are only listened to while there is music to lower: until
    // music has been quiet this long, then their captures stop and cost nothing.
    private const double MusicGraceSeconds = 30;
    private const double RetryDelaySeconds = 5.0;
    private const int TimelineCapacity = 2048;
    private const int CueCapacity = 256;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DuckingEnvelope _envelope = new();       // game cues
    private readonly DuckingEnvelope _focusEnvelope = new();  // the app in front
    private readonly DuckingEnvelope _callEnvelope = new();   // someone speaking in a call
    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "LockApp",
        "TextInputHost", "ApplicationFrameHost", "SystemSettings", "Taskmgr", "dwm", "csrss", "winlogon",
        "PowerToys", "PowerToys.PowerLauncher", "Earshot", "Ebb", "WindowsTerminal", "conhost",
    };
    private readonly MusicSessionController _music;
    private readonly object _stateLock = new();
    private readonly object _ringLock = new();
    private readonly object _recordLock = new();
    private readonly TimelinePoint[] _timeline = new TimelinePoint[TimelineCapacity];
    private readonly CueEvent[] _cues = new CueEvent[CueCapacity];
    private readonly Timer _detectTimer;

    private AppSettings _settings = new();
    private SoundPreset _preset;
    private ProcessLoopbackCapture? _capture;
    private CueAnalyzer? _analyzer;
    private DetectedGame? _game;
    private EngineStatus _status;
    private WaveFileWriter? _recorder;
    private float[] _recordBuffer = Array.Empty<float>();
    private long _timelineCount;
    private long _cueCount;
    private double _lastAudioTime = double.NegativeInfinity;
    private double _retryAfter;
    private volatile float _gameLevelDb = -120;
    private volatile bool _enabled = true;
    private volatile bool _clutch;
    private double _clutchDb;
    private double _clutchDepthDb = 30;
    private volatile HashSet<string> _runningGameIds = new();
    private readonly object _statsLock = new();
    private SessionTracker? _session;
    private SessionStats? _lastSession;
    private bool _started;
    private bool _disposed;
    private ForegroundTracker? _foreground;
    private Listener? _focus;
    private Listener? _call;
    private readonly Dictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? _playingMediaSource;
    private volatile string? _autoMusicSource; // the playing app ducked as music without being in the list

    /// <summary>A capture of one app (the one in front, or a call app) and what it hears.</summary>
    private sealed class Listener
    {
        public required int ProcessId { get; init; }
        public required string ProcessName { get; init; }
        public required string DisplayName { get; init; }
        public required string Rule { get; init; }
        public required ProcessLoopbackCapture Capture { get; init; }
        public required ActivityAnalyzer Analyzer { get; init; }
        public bool Speaking;
    }

    public AdaptiveAudioEngine(string dataDirectory)
    {
        _preset = _settings.GetPreset(BuiltInPresets.BalancedId);
        _status = new EngineStatus(EngineState.Starting, _preset.Name);
        _music = new MusicSessionController(new VolumeJournal(dataDirectory), OnControlTick);
        _music.Error += (_, ex) => SetStatus(Status with { State = EngineState.Error, Message = ex.Message });
        _detectTimer = new Timer(_ => DetectTick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Seconds since the engine was created; the clock used for timeline and cue times.</summary>
    public double Now => _clock.Elapsed.TotalSeconds;

    public EngineStatus Status
    {
        get { lock (_stateLock) return _status; }
    }

    public event EventHandler<EngineStatus>? StatusChanged;

    /// <summary>Raised on the capture thread for every cue that was judged. Keep handlers fast.</summary>
    public event EventHandler<CueEvent>? CueJudged;

    public double CurrentDuckDb => Volatile.Read(ref _totalDuckDb);
    private double _totalDuckDb;
    public double MusicLevelDb => _music.MusicLevelDb;
    public double GameLevelDb => _gameLevelDb;
    public IReadOnlyList<MusicSessionInfo> MusicSessions => _music.Sessions;
    public SoundPreset ActivePreset { get { lock (_stateLock) return _preset; } }
    public GameEntry? CurrentGame { get { lock (_stateLock) return _game?.Game; } }
    public bool IsRecording { get { lock (_recordLock) return _recorder is not null; } }

    /// <summary>Clutch mode: the music is held right down until switched off.</summary>
    public bool IsClutch => _clutch;

    /// <summary>Ids of library games running right now (refreshed every couple of seconds).</summary>
    public IReadOnlySet<string> RunningGameIds => _runningGameIds;

    /// <summary>Raised on a timer thread when the set of running library games changes.</summary>
    public event EventHandler? RunningGamesChanged;

    /// <summary>Raised on a background thread when the window in front changes.</summary>
    public event EventHandler? ForegroundChanged;

    /// <summary>The session in progress, if Ebb is listening to a game.</summary>
    public SessionStats? CurrentSession
    {
        get { lock (_statsLock) return _session?.Snapshot(DateTime.Now); }
    }

    /// <summary>The most recent finished session.</summary>
    public SessionStats? LastSession
    {
        get { lock (_statsLock) return _lastSession; }
    }

    public event EventHandler<SessionStats>? SessionEnded;

    public void SetClutch(bool on)
    {
        _clutch = on;
        _music.Wake();
    }

    public void SetPlayingMediaSource(string? processName)
    {
        string? next = string.IsNullOrWhiteSpace(processName) ? null : processName.Trim();
        if (string.Equals(_playingMediaSource, next, StringComparison.OrdinalIgnoreCase)) return;
        _playingMediaSource = next;
        UpdateAutoMusicSources();
    }

    public void Start(AppSettings settings)
    {
        if (_started) throw new InvalidOperationException("Already started.");
        _started = true;
        ApplySettings(settings);

        if (!ProcessLoopbackCapture.IsSupported)
        {
            SetStatus(new EngineStatus(EngineState.Unsupported, _preset.Name,
                Message: "Ebb needs Windows 10 version 2004 or later, or Windows 11, to listen to a single app."));
        }

        _music.MusicStarted += (_, _) => _detectTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(DetectIntervalSeconds));
        _music.Start();
        _foreground = new ForegroundTracker();
        // Re-evaluate soon after an app switch, once the user has settled (alt-tabbing past windows).
        _foreground.Changed += (_, _) =>
        {
            _detectTimer.Change(TimeSpan.FromMilliseconds(350), TimeSpan.FromSeconds(DetectIntervalSeconds));
            ForegroundChanged?.Invoke(this, EventArgs.Empty);
        };
        _detectTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(DetectIntervalSeconds));
    }

    /// <summary>Level of whatever has priority (game or app in front), dBFS.</summary>
    public double PriorityLevelDb => _gameLevelDb;

    /// <summary>Applies new settings live. The engine keeps its own copy.</summary>
    public void ApplySettings(AppSettings settings)
    {
        var copy = settings.Clone();
        lock (_stateLock)
        {
            _settings = copy;
            _enabled = copy.Enabled;
            Volatile.Write(ref _clutchDepthDb, copy.ClutchDepthDb);
            _preset = copy.PresetFor(_game?.Game);
            ConfigurePreset();
        }

        _music.SetSources(copy.MusicSources.Where(s => s.Enabled).Select(s => s.ProcessName));
        UpdateAutoMusicSources();
        if (!copy.Enabled)
        {
            _envelope.Clear();
            _focusEnvelope.Clear();
            _callEnvelope.Clear();
        }
        if (_started) SetStatus(Status with { PresetName = ActivePreset.Name });
        _detectTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(DetectIntervalSeconds));
    }

    /// <summary>Copies timeline points newer than <paramref name="since"/> (oldest first).</summary>
    public List<TimelinePoint> GetTimeline(double since)
    {
        lock (_ringLock) return ReadRing(_timeline, _timelineCount, p => p.Time > since);
    }

    /// <summary>Fills <paramref name="into"/> with timeline points newer than <paramref name="since"/>, reusing its storage.</summary>
    public void CopyTimeline(double since, List<TimelinePoint> into)
    {
        into.Clear();
        lock (_ringLock) ReadRing(_timeline, _timelineCount, p => p.Time > since, into);
    }

    /// <summary>Fills <paramref name="into"/> with cues newer than <paramref name="since"/>, reusing its storage.</summary>
    public void CopyCues(double since, List<CueEvent> into)
    {
        into.Clear();
        lock (_ringLock) ReadRing(_cues, _cueCount, c => c.Time > since, into);
    }

    /// <summary>Copies judged cues newer than <paramref name="since"/> (oldest first).</summary>
    public List<CueEvent> GetCues(double since)
    {
        lock (_ringLock) return ReadRing(_cues, _cueCount, c => c.Time > since);
    }

    /// <summary>
    /// Ducks the music once at full depth so the user can hear how a preset feels
    /// (the active one when <paramref name="preset"/> is null).
    /// </summary>
    public void PreviewDuck(SoundPreset? preset = null)
    {
        SoundPreset active;
        AppSettings settings;
        lock (_stateLock)
        {
            active = _preset;
            settings = _settings;
        }

        var target = preset ?? active;
        if (preset is not null)
        {
            var ducking = preset.Ducking.Clone();
            ducking.MaxDuckDb *= settings.DuckStrength;
            _envelope.Configure(ducking);
            int restoreMs = (int)(preset.Ducking.HoldMs * 2 + preset.Ducking.ReleaseMs * 1.5 + 200);
            _previewRestore?.Dispose();
            _previewRestore = new Timer(_ => { lock (_stateLock) ConfigurePreset(); }, null, restoreMs, Timeout.Infinite);
        }
        _envelope.Request(target.Ducking.MaxDuckDb * settings.DuckStrength, 1.0, Now);
        _music.Wake();
    }

    private Timer? _previewRestore;

    /// <summary>Records the captured game audio to a WAV file (useful for tuning detection).</summary>
    public void StartRecording(string path)
    {
        lock (_recordLock)
        {
            _recorder?.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _recorder = new WaveFileWriter(path,
                WaveFormat.CreateIeeeFloatWaveFormat(ProcessLoopbackCapture.SampleRate, ProcessLoopbackCapture.Channels));
        }
    }

    public void StopRecording()
    {
        lock (_recordLock)
        {
            _recorder?.Dispose();
            _recorder = null;
        }
    }

    // ---- Game detection and capture lifecycle (timer thread) ----

    private void DetectTick()
    {
        if (_disposed || !ProcessLoopbackCapture.IsSupported) return;
        if (!Monitor.TryEnter(_detectTimer)) return; // previous tick still running
        try
        {
            AppSettings settings;
            lock (_stateLock) settings = _settings;

            var processes = ProcessScanner.Snapshot();
            var running = GameDetector.RunningGameIds(settings.Games, processes);
            if (!running.SetEquals(_runningGameIds))
            {
                _runningGameIds = running;
                RunningGamesChanged?.Invoke(this, EventArgs.Empty);
            }

            if (!settings.Enabled)
            {
                StopCapture();
                StopListener(ref _focus);
                StopListener(ref _call);
                SetStatus(new EngineStatus(EngineState.Disabled, ActivePreset.Name, Message: "Ducking is paused."));
                return;
            }

            bool musicOn = _music.HeardWithin(MusicGraceSeconds);
            if (musicOn) UpdateCall(settings, processes);
            else StopListener(ref _call);

            var current = _game;
            var found = settings.GameMode && running.Count > 0 ? GameDetector.Find(settings.Games, processes, current?.ProcessId ?? 0) : null;

            if (found is null)
            {
                if (current is not null) StopCapture();
                lock (_stateLock)
                {
                    _preset = settings.PresetFor(null);
                    ConfigurePreset();
                }
                if (musicOn) UpdateFocus(settings, processes);
                else StopListener(ref _focus);
                var focus = _focus;
                SetStatus(focus is not null
                    ? new EngineStatus(EngineState.Listening, ActivePreset.Name, focus.DisplayName, focus.ProcessName,
                        Mode: EngineMode.Focus, CallName: _call?.DisplayName)
                    : new EngineStatus(EngineState.WaitingForGame, ActivePreset.Name,
                        Message: musicOn ? "Waiting for something to give priority to." : "Resting until music plays.",
                        CallName: _call?.DisplayName));
                return;
            }

            StopListener(ref _focus); // a game takes over from the app in front

            if (current is not null && current.ProcessId == found.ProcessId && _capture is not null)
            {
                if (Status.CallName != _call?.DisplayName) SetStatus(Status with { CallName = _call?.DisplayName });
                return; // still listening
            }

            if (Now < _retryAfter) return;

            StopCapture();
            StartCapture(found, settings);
        }
        catch (Exception ex)
        {
            SetStatus(Status with { State = EngineState.Error, Message = ex.Message });
        }
        finally
        {
            Monitor.Exit(_detectTimer);
        }
    }

    private void StartCapture(DetectedGame game, AppSettings settings)
    {
        lock (_stateLock)
        {
            _game = game;
            _preset = settings.PresetFor(game.Game);
            ConfigurePreset();
        }

        var analyzer = new CueAnalyzer(ProcessLoopbackCapture.SampleRate)
        {
            Sensitivity = EffectiveSensitivity(),
        };
        analyzer.CueDetected += OnCueDetected;

        try
        {
            var capture = ProcessLoopbackCapture.StartAsync(game.ProcessId).GetAwaiter().GetResult();
            capture.DataAvailable += OnAudio;
            capture.Faulted += OnCaptureFaulted;
            lock (_stateLock)
            {
                _analyzer = analyzer;
                _capture = capture;
            }

            string gameName = game.Game.Name;
            lock (_statsLock) _session = new SessionTracker(gameName, ActivePreset.Name, DateTime.Now);
            SetStatus(new EngineStatus(EngineState.Listening, ActivePreset.Name, gameName, game.ProcessName,
                Mode: EngineMode.Game, CallName: _call?.DisplayName));
        }
        catch (Exception ex)
        {
            lock (_stateLock) _game = null;
            _retryAfter = Now + RetryDelaySeconds;
            SetStatus(new EngineStatus(EngineState.Error, ActivePreset.Name, game.ProcessName, game.ProcessName,
                $"Couldn't listen to {game.ProcessName}: {ex.Message}"));
        }
    }

    private void StopCapture()
    {
        ProcessLoopbackCapture? capture;
        lock (_stateLock)
        {
            capture = _capture;
            _capture = null;
            _analyzer = null;
            _game = null;
        }

        if (capture is not null)
        {
            capture.DataAvailable -= OnAudio;
            capture.Faulted -= OnCaptureFaulted;
            capture.Dispose();
        }

        _envelope.Clear();
        _gameLevelDb = -120;

        SessionStats? ended = null;
        lock (_statsLock)
        {
            if (_session is not null)
            {
                ended = _session.Snapshot(DateTime.Now);
                _session = null;
                // Ignore blips (a launcher starting and stopping) so they don't replace a real session.
                if (ended.Duration.TotalSeconds >= 20) _lastSession = ended;
                else ended = null;
            }
        }
        if (ended is not null) SessionEnded?.Invoke(this, ended);
    }

    private void OnCaptureFaulted(object? sender, Exception ex)
    {
        _retryAfter = Now + RetryDelaySeconds;
        // Dispose off the capture thread.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            StopCapture();
            SetStatus(new EngineStatus(EngineState.Error, ActivePreset.Name, Message: $"Audio capture stopped: {ex.Message}"));
        });
    }

    // ---- Focus and call listeners (timer thread) ----

    private void UpdateFocus(AppSettings settings, List<ProcessEntry> processes)
    {
        int pid = _foreground?.ProcessId ?? 0;
        string? name = null;
        foreach (var p in processes) if (p.ProcessId == pid) { name = p.Name; break; }

        bool qualifies = settings.FocusMode && name is not null && pid != Environment.ProcessId
                         && !ShellProcesses.Contains(name) && !settings.IsMusicSource(name) && !settings.IsCallApp(name)
                         && !string.Equals(name, _autoMusicSource, StringComparison.OrdinalIgnoreCase)
                         && settings.RuleFor(name) != AppRule.Never;
        if (!qualifies)
        {
            StopListener(ref _focus);
            return;
        }
        if (_focus is not null && _focus.ProcessId == pid) return;
        StopListener(ref _focus);
        _focus = StartListener(pid, name!, settings.RuleFor(name!), settings);
    }

    private void UpdateCall(AppSettings settings, List<ProcessEntry> processes)
    {
        ProcessEntry? app = null;
        if (settings.CallsMode)
            foreach (var callName in settings.CallApps)
                if (ProcessScanner.Root(processes, callName) is { } root) { app = root; break; }

        if (app is null)
        {
            StopListener(ref _call);
            return;
        }
        if (_call is not null && _call.ProcessId == app.Value.ProcessId) return;
        StopListener(ref _call);
        _call = StartListener(app.Value.ProcessId, app.Value.Name, AppRule.Voice, settings);
    }

    private Listener? StartListener(int pid, string name, string rule, AppSettings settings)
    {
        var analyzer = new ActivityAnalyzer(ProcessLoopbackCapture.SampleRate) { Sensitivity = settings.Sensitivity };
        try
        {
            var capture = ProcessLoopbackCapture.StartAsync(pid).GetAwaiter().GetResult();
            var listener = new Listener
            {
                ProcessId = pid, ProcessName = name, DisplayName = DisplayName(pid, name), Rule = rule,
                Capture = capture, Analyzer = analyzer,
            };
            bool isCall = rule == AppRule.Voice && settings.IsCallApp(name);
            analyzer.Frame += frame => OnActivity(listener, frame, isCall);
            capture.DataAvailable += (samples, channels, _) =>
            {
                analyzer.Process(samples, channels);
                if (!isCall) _gameLevelDb = analyzer.LastFrame.LevelDb;
                if (!isCall) Volatile.Write(ref _lastAudioTime, Now);
            };
            capture.Faulted += (_, _) => ThreadPool.QueueUserWorkItem(_ =>
            {
                if (ReferenceEquals(_focus, listener)) StopListener(ref _focus);
                if (ReferenceEquals(_call, listener)) StopListener(ref _call);
            });
            return listener;
        }
        catch (Exception)
        {
            return null; // protected or exited process: try again on the next tick
        }
    }

    private void StopListener(ref Listener? slot)
    {
        var listener = Interlocked.Exchange(ref slot, null);
        if (listener is null) return;
        try { listener.Capture.Dispose(); } catch (Exception) { }
    }

    private void OnActivity(Listener listener, ActivityFrame frame, bool isCall)
    {
        AppSettings settings;
        lock (_stateLock) settings = _settings;

        // Calls and voice-only apps follow speech; other apps follow any sustained sound.
        float drive = listener.Rule == AppRule.Voice ? frame.Speech : Math.Max(frame.Activity, frame.Speech);
        double threshold = listener.Rule == AppRule.Voice ? 0.45 : 0.5;
        bool speaking = drive >= threshold;
        double now = Now;

        if (_enabled && speaking)
        {
            var ducking = isCall ? settings.CallDucking : settings.FocusDucking;
            double depth = ducking.MaxDuckDb * settings.DuckStrength * (0.75 + 0.25 * Math.Clamp((drive - threshold) / (1 - threshold), 0, 1));
            (isCall ? _callEnvelope : _focusEnvelope).Request(depth, 1.0, now);
            _music.Wake();
        }

        // A moment for the timeline when speech starts.
        if (speaking && !listener.Speaking && frame.Speech >= 0.45)
        {
            var judged = new CueEvent(now, CueCategory.Voice, frame.Speech, _enabled ? 1f : 0f);
            lock (_ringLock) _cues[_cueCount++ % CueCapacity] = judged;
            CueJudged?.Invoke(this, judged);
        }
        listener.Speaking = speaking;
    }

    private string DisplayName(int pid, string name)
    {
        lock (_displayNames)
            if (_displayNames.TryGetValue(name, out var cached)) return cached;
        string display = name;
        try
        {
            using var process = Process.GetProcessById(pid);
            var description = process.MainModule?.FileVersionInfo.FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) display = description!.Trim();
        }
        catch (Exception) { }
        lock (_displayNames) _displayNames[name] = display;
        return display;
    }

    // ---- Audio path (capture thread) ----

    private void OnAudio(ReadOnlySpan<float> samples, int channels, int sampleRate)
    {
        var analyzer = _analyzer;
        if (analyzer is null) return;

        analyzer.Process(samples, channels);
        _gameLevelDb = analyzer.LastFrame.PeakDb;
        Volatile.Write(ref _lastAudioTime, Now);

        lock (_recordLock)
        {
            if (_recorder is not null)
            {
                if (_recordBuffer.Length < samples.Length) _recordBuffer = new float[samples.Length];
                samples.CopyTo(_recordBuffer);
                _recorder.WriteSamples(_recordBuffer, 0, samples.Length);
            }
        }
    }

    private void OnCueDetected(CueDetection cue)
    {
        SoundPreset profile;
        AppSettings settings;
        lock (_stateLock)
        {
            profile = _preset;
            settings = _settings;
        }

        double now = Now;
        double importance = ImportanceModel.Evaluate(cue, profile.Weights, _music.MusicLevelDb);
        if (_enabled && importance > 0)
        {
            double maxDepth = profile.Ducking.MaxDuckDb * settings.DuckStrength;
            _envelope.Request(maxDepth * importance, ImportanceModel.HoldScale(cue.Category), now);
            _music.Wake();
        }

        lock (_statsLock) _session?.Count(cue.Category, _enabled && importance > 0.02);

        var judged = new CueEvent(now, cue.Category, cue.Confidence, (float)importance);
        lock (_ringLock) _cues[_cueCount++ % CueCapacity] = judged;
        CueJudged?.Invoke(this, judged);
    }

    // ---- Control loop (music thread) ----

    private double OnControlTick(double _, double dt)
    {
        double now = Now;
        double duck = Math.Max(_envelope.Tick(now, dt), Math.Max(_focusEnvelope.Tick(now, dt), _callEnvelope.Tick(now, dt)));

        // Clutch mode glides in quickly and out gently, layered under the cue envelope.
        double clutchTarget = _clutch ? Volatile.Read(ref _clutchDepthDb) : 0;
        double tau = clutchTarget > _clutchDb ? 0.06 : 0.35;
        _clutchDb += (clutchTarget - _clutchDb) * (1 - Math.Exp(-Math.Min(dt, 0.1) / tau));
        if (Math.Abs(_clutchDb - clutchTarget) < 0.05) _clutchDb = clutchTarget;
        duck = Math.Max(duck, _clutchDb);
        Volatile.Write(ref _totalDuckDb, duck);

        lock (_statsLock) _session?.Tick(Math.Min(dt, 0.1), duck);

        if (now - Volatile.Read(ref _lastAudioTime) > 0.25) _gameLevelDb = -120; // game is silent

        var point = new TimelinePoint(now, _gameLevelDb, (float)_music.MusicLevelDb, (float)duck);
        lock (_ringLock) _timeline[_timelineCount++ % TimelineCapacity] = point;

        return DuckingEnvelope.DbToGain(duck);
    }

    // ---- Helpers ----

    /// <summary>Call with <see cref="_stateLock"/> held.</summary>
    private void ConfigurePreset()
    {
        var ducking = _preset.Ducking.Clone();
        ducking.MaxDuckDb *= _settings.DuckStrength;
        _envelope.Configure(ducking);
        _focusEnvelope.Configure(_settings.FocusDucking);
        _callEnvelope.Configure(_settings.CallDucking);
        if (_analyzer is not null) _analyzer.Sensitivity = EffectiveSensitivity();
    }

    private double EffectiveSensitivity() => Math.Clamp(_settings.Sensitivity + _preset.SensitivityOffset, 0, 1);

    private void UpdateAutoMusicSources()
    {
        AppSettings settings;
        lock (_stateLock) settings = _settings;
        string? candidate = _playingMediaSource;
        bool allowed = MusicSourceDetector.IsAutoMediaSourceAllowed(candidate, settings, ShellProcesses);
        _autoMusicSource = allowed ? candidate : null; // Focus must never listen to the app it is ducking
        IEnumerable<string> media = allowed ? new[] { candidate! } : Array.Empty<string>();
        _music.SetAutoMediaSources(media, MusicSourceDetector.BlockedAutoProcesses(settings, ShellProcesses));
    }

    private void SetStatus(EngineStatus status)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = status != _status;
            _status = status;
        }
        if (changed) StatusChanged?.Invoke(this, status);
    }

    private static List<T> ReadRing<T>(T[] ring, long count, Func<T, bool> include, List<T>? result = null)
    {
        int available = (int)Math.Min(count, ring.Length);
        result ??= new List<T>();
        for (long i = count - available; i < count; i++)
        {
            var item = ring[i % ring.Length];
            if (include(item)) result.Add(item);
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detectTimer.Change(Timeout.Infinite, Timeout.Infinite);
        lock (_detectTimer) { } // wait for an in-flight detection tick
        _detectTimer.Dispose();
        _foreground?.Dispose();
        StopCapture();
        StopListener(ref _focus);
        StopListener(ref _call);
        StopRecording();
        _music.Dispose(); // restores every music app to the user's volume
    }

    private sealed class SessionTracker
    {
        private readonly string _game;
        private readonly string _preset;
        private readonly DateTime _started;
        private readonly int[] _counts = new int[4];
        private int _actedOn;
        private double _lowered;
        private double _deepest;

        public SessionTracker(string game, string preset, DateTime started)
        {
            _game = game;
            _preset = preset;
            _started = started;
        }

        public void Count(CueCategory category, bool actedOn)
        {
            _counts[(int)category]++;
            if (actedOn) _actedOn++;
        }

        public void Tick(double dt, double duckDb)
        {
            if (duckDb > 1) _lowered += dt;
            if (duckDb > _deepest) _deepest = duckDb;
        }

        public SessionStats Snapshot(DateTime now) => new(_game, _preset, _started, now - _started,
            _counts.Sum(), _actedOn, _lowered, _deepest,
            _counts[(int)CueCategory.Footstep], _counts[(int)CueCategory.Voice],
            _counts[(int)CueCategory.Utility], _counts[(int)CueCategory.Impact]);
    }
}