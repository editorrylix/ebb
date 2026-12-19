namespace Earshot.Core.Analysis;

/// <summary>The kinds of game sound Earshot recognises.</summary>
public enum CueCategory
{
    /// <summary>Short, body-heavy transients that repeat rhythmically: footsteps and movement.</summary>
    Footstep,

    /// <summary>Sustained, harmonic energy in the speech band: teammate comms and voice lines.</summary>
    Voice,

    /// <summary>Bright mechanical or tonal transients: reloads, ability sounds, spike or bomb beeps.</summary>
    Utility,

    /// <summary>Loud broadband transients: gunfire and explosions. Usually audible anyway.</summary>
    Impact,
}

/// <summary>A detected sound that may matter to the player.</summary>
/// <param name="Category">What the sound most likely is.</param>
/// <param name="Confidence">0..1, how sure the classifier is.</param>
/// <param name="PeakDb">Peak level of the sound in dBFS (as rendered by the game).</param>
/// <param name="SnrDb">How far the sound stands out from the game's own background, in dB.</param>
/// <param name="TimeSeconds">Stream time of the detection.</param>
public readonly record struct CueDetection(
    CueCategory Category,
    float Confidence,
    float PeakDb,
    float SnrDb,
    double TimeSeconds);

/// <summary>Per-frame analysis state, for meters and diagnostics.</summary>
public readonly record struct AnalysisFrame(
    double TimeSeconds,
    float PeakDb,
    float RmsDb,
    float MaxSnrDb,
    float OnsetStrengthDb,
    float VoiceActivity);
