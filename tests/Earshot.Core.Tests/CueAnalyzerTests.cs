using Earshot.Core.Analysis;

namespace Earshot.Core.Tests;

public class CueAnalyzerTests
{
    private static List<CueDetection> Analyze(float[] mono, double sensitivity = 0.5)
    {
        var analyzer = new CueAnalyzer(SignalFactory.Rate) { Sensitivity = sensitivity };
        var detections = new List<CueDetection>();
        analyzer.CueDetected += detections.Add;
        // Feed in packet-sized chunks, as WASAPI would.
        for (int i = 0; i < mono.Length; i += 480)
            analyzer.Process(mono.AsSpan(i, Math.Min(480, mono.Length - i)), 1);
        return detections;
    }

    [Fact]
    public void SteadyAmbience_ProducesNoCues()
    {
        var f = new SignalFactory();
        var audio = f.Silence(6);
        f.AddAmbience(audio, -45);

        var cues = Analyze(audio, sensitivity: 0.7);

        Assert.Empty(cues);
    }

    [Fact]
    public void QuietRhythmicFootsteps_AreDetectedAsFootsteps()
    {
        var f = new SignalFactory();
        var audio = f.Silence(8);
        f.AddAmbience(audio, -50);
        f.AddImpact(audio, 1.0, -4); // something loud earlier sets the game's loudness reference
        for (double t = 4.0; t < 7.5; t += 0.45)
            f.AddFootstep(audio, t, -30);

        var steps = Analyze(audio).Where(c => c.TimeSeconds > 3.9).ToList();

        Assert.True(steps.Count >= 6, $"Expected most of the 8 steps to be detected, got {steps.Count}.");
        int footsteps = steps.Count(c => c.Category == CueCategory.Footstep);
        Assert.True(footsteps >= steps.Count * 0.75,
            $"Expected footsteps, got: {string.Join(", ", steps.Select(s => s.Category))}");
    }

    [Fact]
    public void RhythmRaisesFootstepConfidence()
    {
        // The same faint step at t = 6.0, once on its own and once at the end of a walking rhythm.
        float[] Build(bool walking)
        {
            var f = new SignalFactory(7);
            var audio = f.Silence(7);
            f.AddAmbience(audio, -50);
            f.AddImpact(audio, 1.0, -4);
            if (walking)
                for (double t = 4.2; t < 5.9; t += 0.45)
                    f.AddFootstep(audio, t, -37);
            f.AddFootstep(audio, 6.0, -37);
            return audio;
        }

        static float ConfidenceAt6(List<CueDetection> cues) =>
            cues.Where(c => c.TimeSeconds is > 5.95 and < 6.1).Select(c => c.Confidence).DefaultIfEmpty(0).Max();

        float alone = ConfidenceAt6(Analyze(Build(walking: false)));
        float inRhythm = ConfidenceAt6(Analyze(Build(walking: true)));

        Assert.True(alone > 0, "The single step should still be detected.");
        Assert.True(inRhythm > alone, $"In rhythm {inRhythm:F2} should beat alone {alone:F2}.");
    }

    [Fact]
    public void LoudBroadbandBursts_AreDetectedAsImpacts()
    {
        var f = new SignalFactory();
        var audio = f.Silence(6);
        f.AddAmbience(audio, -50);
        f.AddImpact(audio, 2.0, -3);
        f.AddImpact(audio, 3.5, -2);
        f.AddImpact(audio, 5.0, -3);

        var cues = Analyze(audio);

        Assert.True(cues.Count(c => c.Category == CueCategory.Impact) >= 2,
            $"Got: {string.Join(", ", cues.Select(c => $"{c.Category}@{c.TimeSeconds:F2}"))}");
    }

    [Fact]
    public void SustainedSpeech_IsDetectedAsVoice()
    {
        var f = new SignalFactory();
        var audio = f.Silence(6);
        f.AddAmbience(audio, -50);
        f.AddVoice(audio, 2.5, 2.5, -24);

        var cues = Analyze(audio);

        Assert.Contains(cues, c => c.Category == CueCategory.Voice && c.TimeSeconds is > 2.5 and < 5.2);
    }

    [Fact]
    public void FootstepsDoNotTriggerVoice()
    {
        var f = new SignalFactory();
        var audio = f.Silence(8);
        f.AddAmbience(audio, -50);
        for (double t = 3.0; t < 7.5; t += 0.4)
            f.AddFootstep(audio, t, -28);

        var cues = Analyze(audio);

        Assert.DoesNotContain(cues, c => c.Category == CueCategory.Voice);
    }

    [Fact]
    public void HigherSensitivity_DetectsFainterSounds()
    {
        var f = new SignalFactory(99);
        var audio = f.Silence(8);
        f.AddAmbience(audio, -46);
        for (double t = 3.0; t < 7.5; t += 0.5)
            f.AddFootstep(audio, t, -40);

        int low = Analyze(audio, 0.0).Count;
        int high = Analyze(audio, 1.0).Count;

        Assert.True(high > low, $"high sensitivity {high} should exceed low sensitivity {low}");
    }
}
