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

public sealed record EngineStatus(
    EngineState State,
    string PresetName,
    string? GameName = null,
    string? ProcessName = null,
    string? Message = null);

/// <summary>One sample of the live timeline: game level, music level and duck depth.</summary>
public readonly record struct TimelinePoint(double Time, float GameLevelDb, float MusicLevelDb, float DuckDb);

/// <summary>A cue as the engine judged it.</summary>
public readonly record struct CueEvent(double Time, CueCategory Category, float Confidence, float Importance);

/// <summary>
/// The adaptive audio pipeline: detect the game, capture only its audio, find the cues that
/// matter, and duck the music smoothly in proportion to their importance.
/// </summary>
public sealed class AdaptiveAudioEngine : IDisposable
{
    private const double DetectIntervalSeconds = 2.0;
    private const double RetryDelaySeconds = 5.0;
    private const int TimelineCapacity = 2048;
    private const int CueCapacity = 256;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DuckingEnvelope _envelope = new();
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
    private bool _started;
    private bool _disposed;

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

    public double CurrentDuckDb => _envelope.CurrentDb;
    public double MusicLevelDb => _music.MusicLevelDb;
    public double GameLevelDb => _gameLevelDb;
    public IReadOnlyList<MusicSessionInfo> MusicSessions => _music.Sessions;
    public SoundPreset ActivePreset { get { lock (_stateLock) return _preset; } }
    public GameEntry? CurrentGame { get { lock (_stateLock) return _game?.Game; } }
    public bool IsRecording { get { lock (_recordLock) return _recorder is not null; } }

    public void Start(AppSettings settings)
    {
        if (_started) throw new InvalidOperationException("Already started.");
        _started = true;
        ApplySettings(settings);

        if (!ProcessLoopbackCapture.IsSupported)
        {
            SetStatus(new EngineStatus(EngineState.Unsupported, _preset.Name,
                Message: "Earshot needs Windows 11 (or Windows 10 build 20348+) to listen to a single game's audio."));
        }

        _music.Start();
        _detectTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(DetectIntervalSeconds));
    }

    /// <summary>Applies new settings live. The engine keeps its own copy.</summary>
    public void ApplySettings(AppSettings settings)
    {
        var copy = settings.Clone();
        lock (_stateLock)
        {
            _settings = copy;
            _enabled = copy.Enabled;
            _preset = copy.PresetFor(_game?.Game);
            ConfigurePreset();
        }

        _music.SetSources(copy.MusicSources.Where(s => s.Enabled).Select(s => s.ProcessName));
        if (!copy.Enabled) _envelope.Clear();
        if (_started) SetStatus(Status with { PresetName = ActivePreset.Name });
        _detectTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(DetectIntervalSeconds));
    }

    /// <summary>Copies timeline points newer than <paramref name="since"/> (oldest first).</summary>
    public List<TimelinePoint> GetTimeline(double since)
    {
        lock (_ringLock) return ReadRing(_timeline, _timelineCount, p => p.Time > since);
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

            if (!settings.Enabled)
            {
                StopCapture();
                SetStatus(new EngineStatus(EngineState.Disabled, ActivePreset.Name, Message: "Ducking is paused."));
                return;
            }

            var current = _game;
            var found = GameDetector.Find(settings.Games, current?.ProcessId ?? 0);

            if (found is null)
            {
                if (current is not null) StopCapture();
                lock (_stateLock)
                {
                    _preset = settings.PresetFor(null);
                    ConfigurePreset();
                }
                SetStatus(new EngineStatus(EngineState.WaitingForGame, ActivePreset.Name,
                    Message: "Waiting for a supported game to start."));
                return;
            }

            if (current is not null && current.ProcessId == found.ProcessId && _capture is not null)
                return; // still listening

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
            SetStatus(new EngineStatus(EngineState.Listening, ActivePreset.Name, gameName, game.ProcessName));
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
        }

        var judged = new CueEvent(now, cue.Category, cue.Confidence, (float)importance);
        lock (_ringLock) _cues[_cueCount++ % CueCapacity] = judged;
        CueJudged?.Invoke(this, judged);
    }

    // ---- Control loop (music thread) ----

    private double OnControlTick(double _, double dt)
    {
        double now = Now;
        double duck = _envelope.Tick(now, dt);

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
        if (_analyzer is not null) _analyzer.Sensitivity = EffectiveSensitivity();
    }

    private double EffectiveSensitivity() => Math.Clamp(_settings.Sensitivity + _preset.SensitivityOffset, 0, 1);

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

    private static List<T> ReadRing<T>(T[] ring, long count, Func<T, bool> include)
    {
        int available = (int)Math.Min(count, ring.Length);
        var result = new List<T>();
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
        StopCapture();
        StopRecording();
        _music.Dispose(); // restores every music app to the user's volume
    }
}
