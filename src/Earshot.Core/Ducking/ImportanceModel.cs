using Earshot.Core.Analysis;
using Earshot.Core.Settings;

namespace Earshot.Core.Ducking;

/// <summary>
/// Turns a detected cue into a ducking request. The depth depends on three things:
/// <list type="bullet">
/// <item>how much this kind of sound matters in the current game (profile weights),</item>
/// <item>how sure the classifier is, and</item>
/// <item>how likely the music is to mask it. A faint footstep under loud music needs a deep
/// duck; a gunshot that is already louder than the music needs very little.</item>
/// </list>
/// </summary>
public static class ImportanceModel
{
    /// <summary>Music quieter than this can't mask anything, so it is never ducked.</summary>
    public const double MusicSilentDb = -55;

    /// <summary>Cue-to-music margin (dB) at which a cue is clearly audible over the music.</summary>
    private const double ClearMarginDb = 6;

    /// <summary>Width of the transition from "fully masked" to "clearly audible", in dB.</summary>
    private const double MaskingRangeDb = 24;

    /// <summary>Share of the duck kept even when the cue is clearly audible.</summary>
    private const double MinimumShare = 0.3;

    /// <summary>Relative hold time per category: speech continues, impacts are momentary.</summary>
    public static double HoldScale(CueCategory category) => category switch
    {
        CueCategory.Voice => 1.2,
        CueCategory.Footstep => 1.0,
        CueCategory.Utility => 0.9,
        CueCategory.Impact => 0.6,
        _ => 1.0,
    };

    /// <summary>Returns importance 0..1 for a cue, given the unducked music level in dBFS.</summary>
    public static double Evaluate(in CueDetection cue, CueWeights weights, double musicLevelDb)
    {
        if (musicLevelDb <= MusicSilentDb) return 0;

        double weight = Math.Clamp(weights.Get(cue.Category), 0, 1);
        if (weight <= 0) return 0;

        return Math.Clamp(weight * cue.Confidence * MaskingFactor(cue.PeakDb, musicLevelDb), 0, 1);
    }

    /// <summary>
    /// 1 when the cue is buried under the music, falling to <see cref="MinimumShare"/> when it
    /// already stands clearly above it.
    /// </summary>
    public static double MaskingFactor(double cuePeakDb, double musicLevelDb)
    {
        double margin = cuePeakDb - musicLevelDb;
        double need = Math.Clamp((ClearMarginDb - margin) / MaskingRangeDb, 0, 1);
        return MinimumShare + (1 - MinimumShare) * need;
    }
}
