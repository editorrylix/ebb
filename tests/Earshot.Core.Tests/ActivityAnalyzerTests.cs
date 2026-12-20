using Earshot.Core.Analysis;
using Earshot.Core.Engine;
using Earshot.Core.Settings;
using Xunit;

namespace Earshot.Core.Tests;

public class ActivityAnalyzerTests
{
    private const int Rate = 48000;

    /// <summary>Feeds mono samples (as stereo) in 10 ms blocks and returns every analysed frame.</summary>
    private static List<ActivityFrame> Run(Func<double, double> signal, double seconds)
    {
        var analyzer = new ActivityAnalyzer(Rate);
        var frames = new List<ActivityFrame>();
        analyzer.Frame += frames.Add;
        int block = Rate / 100;
        var buffer = new float[block * 2];
        int total = (int)(seconds * Rate);
        for (int start = 0; start < total; start += block)
        {
            for (int i = 0; i < block; i++)
            {
                float s = (float)signal((start + i) / (double)Rate);
                buffer[2 * i] = s;
                buffer[2 * i + 1] = s;
            }
            analyzer.Process(buffer, 2);
        }
        return frames;
    }

    private static double Harmonic(double t, double f0) =>
        (Math.Sin(2 * Math.PI * f0 * t) + 0.5 * Math.Sin(4 * Math.PI * f0 * t) + 0.3 * Math.Sin(6 * Math.PI * f0 * t)) / 1.8;

    [Fact]
    public void SilenceIsNothing()
    {
        var frames = Run(_ => 0, 2);
        Assert.All(frames, f => Assert.True(f.Activity < 0.05 && f.Speech < 0.05));
    }

    [Fact]
    public void SteadyMusicIsActiveButNotSpeech()
    {
        // A sustained chord: constant level, voiced all the time.
        var frames = Run(t => 0.2 * (Harmonic(t, 220) + Harmonic(t, 277)) / 2, 3);
        var tail = frames.Skip(frames.Count / 2).ToList();
        Assert.True(tail.Average(f => f.Activity) > 0.8, $"activity {tail.Average(f => f.Activity):0.00}");
        Assert.True(tail.Average(f => f.Speech) < 0.45, $"speech {tail.Average(f => f.Speech):0.00}");
    }

    [Fact]
    public void SyllabicVoiceReadsAsSpeech()
    {
        // Voiced syllables (~140 Hz with a little vibrato) of 160 ms separated by 110 ms gaps of faint breath noise.
        var random = new Random(7);
        var frames = Run(t =>
        {
            double phase = t % 0.27;
            if (phase < 0.16)
            {
                double env = Math.Sin(Math.PI * phase / 0.16);
                return 0.25 * env * Harmonic(t, 140 + 8 * Math.Sin(2 * Math.PI * 5 * t));
            }
            return 0.004 * (random.NextDouble() - 0.5);
        }, 4);
        var tail = frames.Skip(frames.Count / 2).ToList();
        Assert.True(tail.Average(f => f.Speech) > 0.5, $"speech {tail.Average(f => f.Speech):0.00}");
    }

    [Fact]
    public void ShortNotificationDoesNotCount()
    {
        // 1 s of silence, an 80 ms chime, then silence again.
        var frames = Run(t => t is > 1.0 and < 1.08 ? 0.3 * Math.Sin(2 * Math.PI * 880 * t) : 0, 2.5);
        Assert.True(frames.Max(f => f.Activity) < 0.5, $"peak activity {frames.Max(f => f.Activity):0.00}");
    }

    [Fact]
    public void RootFindsTheTopProcessOfAnApp()
    {
        var processes = new List<ProcessEntry>
        {
            new(10, "explorer", 1),
            new(20, "Discord", 10),
            new(21, "Discord", 20),
            new(22, "Discord", 20),
        };
        Assert.Equal(20, ProcessScanner.Root(processes, "discord")!.Value.ProcessId);
        Assert.Null(ProcessScanner.Root(processes, "Zoom"));
    }

    [Fact]
    public void SettingsKnowModesAndRules()
    {
        var s = new AppSettings();
        Assert.True(s.FocusMode && s.CallsMode && s.GameMode);
        Assert.True(s.IsCallApp("discord"));
        Assert.True(s.IsMusicSource("spotify"));
        Assert.False(s.IsMusicSource("chrome")); // browsers are opt-in music sources, so videos in them get priority
        s.AppRules.Add(new AppRule { ProcessName = "vlc", Mode = AppRule.Never });
        Assert.Equal(AppRule.Never, s.RuleFor("VLC"));
        Assert.Equal(AppRule.Auto, s.RuleFor("chrome"));

        s.AppRules.Add(new AppRule { ProcessName = "x", Mode = "bogus" });
        s.MergeDefaults();
        Assert.DoesNotContain(s.AppRules, r => r.Mode == "bogus");
    }
}
