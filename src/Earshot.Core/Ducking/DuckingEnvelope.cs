using Earshot.Core.Settings;

namespace Earshot.Core.Ducking;

/// <summary>
/// Smoothly moving music attenuation, in dB. Cue requests set a target depth that is held for
/// a while; the envelope approaches the target with a fast attack and a slow, exponential (in dB,
/// so it sounds even) release. Volume never jumps.
/// </summary>
/// <remarks>
/// <see cref="Request"/> may be called from any thread; <see cref="Tick"/> from one control thread.
/// </remarks>
public sealed class DuckingEnvelope
{
    private const int MaxRequests = 16;
    private const double ActivityTimeConstant = 4.0; // seconds
    private const double SnapDb = 0.05;

    private readonly object _gate = new();
    private readonly (double DepthDb, double ExpiresAt)[] _requests = new (double, double)[MaxRequests];
    private int _requestCount;
    private double _activity;
    private double _lastActivityTime;
    private DuckingSettings _settings = new();

    private double _currentDb;

    /// <summary>Current attenuation in dB (0 = full volume, positive = quieter).</summary>
    public double CurrentDb => Volatile.Read(ref _currentDb);

    /// <summary>Current linear gain for the music (1 = untouched).</summary>
    public double Gain => DbToGain(CurrentDb);

    /// <summary>The depth the envelope is currently moving toward.</summary>
    public double TargetDb { get; private set; }

    /// <summary>Recent cue activity (roughly cues per 4 s), used for adaptive hold.</summary>
    public double Activity
    {
        get { lock (_gate) return _activity; }
    }

    public void Configure(DuckingSettings settings)
    {
        lock (_gate) _settings = settings.Clone();
    }

    /// <summary>Asks for the music to be <paramref name="depthDb"/> quieter, holding for <paramref name="holdScale"/> × the hold time.</summary>
    public void Request(double depthDb, double holdScale, double now)
    {
        if (depthDb <= 0.1) return;

        lock (_gate)
        {
            DecayActivity(now);
            _activity += 1;

            double holdSeconds = _settings.HoldMs / 1000.0 * holdScale;
            if (_settings.AdaptiveHold)
                holdSeconds *= 1 + Math.Min(1.0, _activity / 8.0); // up to 2x when busy

            double expires = now + holdSeconds;

            // Merge with an existing request that this one dominates, otherwise add it.
            for (int i = 0; i < _requestCount; i++)
            {
                if (_requests[i].DepthDb <= depthDb && _requests[i].ExpiresAt <= expires)
                {
                    _requests[i] = (depthDb, expires);
                    return;
                }
            }

            if (_requestCount < MaxRequests)
            {
                _requests[_requestCount++] = (depthDb, expires);
            }
            else
            {
                int soonest = 0;
                for (int i = 1; i < _requestCount; i++)
                    if (_requests[i].ExpiresAt < _requests[soonest].ExpiresAt) soonest = i;
                _requests[soonest] = (depthDb, expires);
            }
        }
    }

    /// <summary>Drops all requests; the envelope then releases smoothly.</summary>
    public void Clear()
    {
        lock (_gate) _requestCount = 0;
    }

    /// <summary>Advances the envelope. Returns the new attenuation in dB.</summary>
    public double Tick(double now, double dt)
    {
        if (dt <= 0) return CurrentDb;
        dt = Math.Min(dt, 0.1); // stay smooth after a stall

        double target = 0;
        DuckingSettings settings;
        lock (_gate)
        {
            settings = _settings;
            int write = 0;
            for (int read = 0; read < _requestCount; read++)
            {
                if (_requests[read].ExpiresAt > now)
                {
                    _requests[write++] = _requests[read];
                    if (_requests[read].DepthDb > target) target = _requests[read].DepthDb;
                }
            }
            _requestCount = write;
            DecayActivity(now);
        }

        target = Math.Min(target, Math.Max(0, settings.MaxDuckDb));
        TargetDb = target;

        double current = CurrentDb;
        bool attacking = target > current;
        double seconds = Math.Max(attacking ? 0.02 : 0.1,
            (attacking ? settings.AttackMs : settings.ReleaseMs) / 1000.0);

        // Exponential approach (reaches ~95% in the attack/release time) with a slew-rate cap so
        // even a deep, fast duck is spread over several ticks instead of one audible step.
        double step = (target - current) * (1 - Math.Exp(-dt / (seconds / 3.0)));
        double maxRate = Math.Max(settings.MaxDuckDb, 6.0) / seconds * (attacking ? 1.0 : 1.5);
        double maxStep = maxRate * dt;
        current += Math.Clamp(step, -maxStep, maxStep);
        if (Math.Abs(current - target) < SnapDb) current = target;

        Volatile.Write(ref _currentDb, current);
        return current;
    }

    public static double DbToGain(double attenuationDb) => Math.Pow(10, -attenuationDb / 20.0);

    private void DecayActivity(double now)
    {
        double elapsed = now - _lastActivityTime;
        if (elapsed > 0)
        {
            _activity *= Math.Exp(-elapsed / ActivityTimeConstant);
            _lastActivityTime = now;
        }
    }
}
