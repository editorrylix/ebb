using Earshot.Core.Analysis;
using Earshot.Core.Ducking;
using Earshot.Core.Settings;

namespace Earshot.Core.Tests;

public class DuckingEnvelopeTests
{
    private const double Dt = 0.015;

    private static DuckingEnvelope Create(DuckingSettings? settings = null)
    {
        var env = new DuckingEnvelope();
        env.Configure(settings ?? new DuckingSettings
            { MaxDuckDb = 18, AttackMs = 50, HoldMs = 700, ReleaseMs = 1500, AdaptiveHold = false });
        return env;
    }

    private static double Run(DuckingEnvelope env, ref double now, double seconds, List<double>? trace = null)
    {
        double value = env.CurrentDb;
        for (double end = now + seconds; now < end; now += Dt)
        {
            value = env.Tick(now, Dt);
            trace?.Add(value);
        }
        return value;
    }

    [Fact]
    public void Ducks_Holds_ThenReturnsToFullVolume()
    {
        var env = Create();
        double now = 0;
        env.Request(12, 1.0, now);

        Assert.InRange(Run(env, ref now, 0.12), 11.0, 12.0);   // attack done
        Assert.InRange(Run(env, ref now, 0.45), 11.9, 12.0);   // still holding
        Assert.Equal(0, Run(env, ref now, 3.0), 2);            // released
        Assert.Equal(1.0, env.Gain, 3);
    }

    [Fact]
    public void NeverJumps()
    {
        var env = Create();
        double now = 0;
        var trace = new List<double>();
        env.Request(18, 1.0, now);
        Run(env, ref now, 0.3, trace);
        env.Request(4, 1.0, now);
        Run(env, ref now, 4, trace);

        double previous = 0;
        foreach (var value in trace)
        {
            Assert.True(Math.Abs(value - previous) <= 18 / 0.05 * Dt + 1e-9,
                $"Step {previous:F2} -> {value:F2} dB is too abrupt.");
            previous = value;
        }
        Assert.True(trace.Take(3).All(v => v < 18), "A deep duck should take several ticks.");
    }

    [Fact]
    public void ReleaseIsGradual()
    {
        var env = Create();
        double now = 0;
        env.Request(15, 1.0, now);
        Run(env, ref now, 0.8); // past the hold
        var trace = new List<double>();
        Run(env, ref now, 2, trace);

        // Monotonic, and still clearly ducked a quarter of a second into the release.
        for (int i = 1; i < trace.Count; i++) Assert.True(trace[i] <= trace[i - 1] + 1e-9);
        Assert.True(trace[(int)(0.25 / Dt)] > 4);
    }

    [Fact]
    public void DeeperRequestWins_AndShallowerOneDoesNotCutItShort()
    {
        var env = Create();
        double now = 0;
        env.Request(15, 1.0, now);
        Run(env, ref now, 0.2);
        env.Request(5, 1.0, now);
        Assert.InRange(Run(env, ref now, 0.3), 14.5, 15.0);
    }

    [Fact]
    public void AdaptiveHold_KeepsMusicDownDuringBusyMoments()
    {
        var settings = new DuckingSettings { MaxDuckDb = 18, AttackMs = 50, HoldMs = 600, ReleaseMs = 1500, AdaptiveHold = true };
        var busy = Create(settings);
        var calm = Create(settings);
        double now = 0, calmNow = 0;

        for (int i = 0; i < 10; i++)
        {
            busy.Request(10, 1.0, now);
            Run(busy, ref now, 0.25);
        }
        calm.Request(10, 1.0, calmNow);
        Run(calm, ref calmNow, 0.25);

        Assert.True(Run(busy, ref now, 0.9) > Run(calm, ref calmNow, 0.9) + 2);
    }

    [Fact]
    public void Clear_ReleasesSmoothly()
    {
        var env = Create();
        double now = 0;
        env.Request(18, 1.0, now);
        Run(env, ref now, 0.2);
        env.Clear();
        double next = env.Tick(now, Dt);
        Assert.True(next > 15, "Clear must not snap the volume back.");
    }
}

public class ImportanceModelTests
{
    private static readonly CueWeights Weights = new() { Footstep = 1, Voice = 0.8, Utility = 0.6, Impact = 0.3 };

    [Fact]
    public void QuietFootstepUnderLoudMusic_OutranksLoudExplosion()
    {
        var footstep = new CueDetection(CueCategory.Footstep, 0.8f, PeakDb: -32, SnrDb: 15, 0);
        var explosion = new CueDetection(CueCategory.Impact, 0.9f, PeakDb: -3, SnrDb: 30, 0);

        double f = ImportanceModel.Evaluate(footstep, Weights, musicLevelDb: -12);
        double e = ImportanceModel.Evaluate(explosion, Weights, musicLevelDb: -12);

        Assert.True(f > 0.6);
        Assert.True(e < 0.2);
    }

    [Fact]
    public void NoMusic_NoDucking()
    {
        var footstep = new CueDetection(CueCategory.Footstep, 1f, -30, 20, 0);
        Assert.Equal(0, ImportanceModel.Evaluate(footstep, Weights, musicLevelDb: -90));
    }

    [Fact]
    public void ZeroWeight_IgnoresCategory()
    {
        var weights = new CueWeights { Impact = 0 };
        var impact = new CueDetection(CueCategory.Impact, 1f, -30, 20, 0);
        Assert.Equal(0, ImportanceModel.Evaluate(impact, weights, -10));
    }

    [Fact]
    public void QuieterMusic_NeedsLessDucking()
    {
        var footstep = new CueDetection(CueCategory.Footstep, 1f, -30, 20, 0);
        Assert.True(ImportanceModel.Evaluate(footstep, Weights, -10) > ImportanceModel.Evaluate(footstep, Weights, -40));
    }
}
