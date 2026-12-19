namespace Earshot.Core.Analysis;

/// <summary>
/// Real-time game-audio analyzer. It tracks the game's own background level per frequency
/// band, finds sounds that stand out from it, and classifies each one by spectral shape,
/// relative loudness, duration and rhythm. It judges sounds by how they behave, not by how
/// loud they are: a quiet footstep can be just as significant as a loud gunshot.
/// </summary>
/// <remarks>
/// Not thread-safe: call <see cref="Process"/> from a single thread (the capture thread).
/// <see cref="Sensitivity"/> may be changed from any thread.
/// </remarks>
public sealed class CueAnalyzer
{
    public const int FftSize = 1024;
    public const int HopSize = 512;

    private const int NumBands = 6;
    private const int Sub = 0, Low = 1, LowMid = 2, Mid = 3, High = 4, Air = 5;

    private static readonly (float Lo, float Hi)[] BandEdgesHz =
    {
        (20, 120),     // Sub: rumble, explosions
        (120, 400),    // Low: footstep body, voice fundamentals
        (400, 1200),   // LowMid: footsteps, voice
        (1200, 3000),  // Mid: voice intelligibility, scuffs, reload clicks
        (3000, 6000),  // High: clicks, beeps, ability sounds
        (6000, 16000), // Air: sparkle, metal, gunshot crack
    };

    private const float AbsoluteGateDb = -72f;   // ignore anything quieter than this, whatever the SNR
    private const float RefractorySeconds = 0.06f;
    private const float BackgroundFallSeconds = 0.25f;      // follows the floor down quickly
    private const float BackgroundNoiseRiseSeconds = 1.0f;  // follows ordinary fluctuation
    private const float BackgroundEventRiseSeconds = 6f;    // barely moves during real sounds
    private const float DeviationSeconds = 1.5f;
    private const float DeviationMultiplier = 2f;           // SNR is measured above mean + 2 x spread
    private const int WarmupHops = 24;
    private const float VoiceSmoothingSeconds = 0.15f;
    private const float VoiceEmitIntervalSeconds = 0.25f;
    private const float LoudRefDecayDbPerSecond = 0.3f;

    private readonly int _sampleRate;
    private readonly double _hopSeconds;
    private readonly Fft _fft = new(FftSize);
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _frame = new float[FftSize];
    private readonly float[] _windowed = new float[FftSize];
    private readonly float[] _hop = new float[HopSize];
    private readonly float[] _power = new float[FftSize / 2 + 1];
    private readonly int[] _bandStart = new int[NumBands];
    private readonly int[] _bandEnd = new int[NumBands];
    private readonly float[] _bandDb = new float[NumBands];
    private readonly float[] _prev1 = new float[NumBands];
    private readonly float[] _prev2 = new float[NumBands];
    private readonly float[] _background = new float[NumBands];
    private readonly float[] _deviation = new float[NumBands];
    private readonly float[] _snr = new float[NumBands];
    private readonly float[] _excess = new float[NumBands];
    private readonly float[] _pendingExcess = new float[NumBands];
    private readonly int _flatStart, _flatEnd;
    private readonly float _norm;
    private readonly float _bgFallAlpha, _bgNoiseRiseAlpha, _bgEventRiseAlpha, _deviationAlpha;
    private readonly float _voiceAlpha;
    private readonly double[] _footstepTimes = new double[4];

    private int _hopFill;
    private long _hopsProcessed;
    private double _lastOnsetTime = double.NegativeInfinity;
    private double _lastVoiceEmit = double.NegativeInfinity;
    private float _voiceActivity;
    private float _loudRefDb = -12f;
    private int _footstepCount;

    private bool _pendingOnset;
    private float _pendingPeakDb;
    private float _pendingSnrDb;
    private float _pendingFlatness;
    private double _pendingTime;

    public CueAnalyzer(int sampleRate = 48000)
    {
        if (sampleRate < 16000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _sampleRate = sampleRate;
        _hopSeconds = (double)HopSize / sampleRate;

        for (int i = 0; i < FftSize; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)));

        float binHz = (float)sampleRate / FftSize;
        int maxBin = FftSize / 2;
        for (int b = 0; b < NumBands; b++)
        {
            _bandStart[b] = Math.Clamp((int)MathF.Round(BandEdgesHz[b].Lo / binHz), 1, maxBin);
            _bandEnd[b] = Math.Clamp((int)MathF.Round(BandEdgesHz[b].Hi / binHz), _bandStart[b] + 1, maxBin + 1);
        }

        _flatStart = Math.Max(1, (int)(150 / binHz));
        _flatEnd = Math.Min(maxBin, (int)(4000 / binHz));

        // A full-scale sine reads about 0 dB in its band (Hann main lobe plus leakage).
        _norm = FftSize * (float)FftSize / 16f * 1.5f;
        _bgFallAlpha = Alpha(BackgroundFallSeconds);
        _bgNoiseRiseAlpha = Alpha(BackgroundNoiseRiseSeconds);
        _bgEventRiseAlpha = Alpha(BackgroundEventRiseSeconds);
        _deviationAlpha = Alpha(DeviationSeconds);
        _voiceAlpha = 1f - MathF.Exp((float)(-_hopSeconds / VoiceSmoothingSeconds));

        Array.Fill(_bandDb, -120f);
        Array.Fill(_prev1, -120f);
        Array.Fill(_prev2, -120f);
        Array.Fill(_background, -120f);
        Array.Fill(_deviation, 2f);
    }

    private float Alpha(float seconds) => 1f - MathF.Exp((float)(-_hopSeconds / seconds));

    /// <summary>
    /// 0 = only obvious sounds, 1 = react to very faint sounds. Default 0.5.
    /// </summary>
    public double Sensitivity { get; set; } = 0.5;

    /// <summary>Stream time in seconds of the most recently analyzed frame.</summary>
    public double TimeSeconds => _hopsProcessed * _hopSeconds;

    public AnalysisFrame LastFrame { get; private set; }

    /// <summary>Raised synchronously from <see cref="Process"/> for each detected cue.</summary>
    public event Action<CueDetection>? CueDetected;

    /// <summary>Feeds interleaved float samples (any channel count) into the analyzer.</summary>
    public void Process(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        int frames = interleaved.Length / channels;
        float inv = 1f / channels;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            int baseIndex = f * channels;
            for (int c = 0; c < channels; c++) sum += interleaved[baseIndex + c];
            _hop[_hopFill++] = sum * inv;
            if (_hopFill == HopSize)
            {
                AnalyzeHop();
                _hopFill = 0;
            }
        }
    }

    public void Reset()
    {
        _hopFill = 0;
        _hopsProcessed = 0;
        Array.Clear(_frame);
        Array.Fill(_bandDb, -120f);
        Array.Fill(_prev1, -120f);
        Array.Fill(_prev2, -120f);
        Array.Fill(_background, -120f);
        Array.Fill(_deviation, 2f);
        _lastOnsetTime = double.NegativeInfinity;
        _lastVoiceEmit = double.NegativeInfinity;
        _voiceActivity = 0;
        _loudRefDb = -12f;
        _footstepCount = 0;
        _pendingOnset = false;
        LastFrame = default;
    }

    private void AnalyzeHop()
    {
        double time = TimeSeconds;
        _hopsProcessed++;

        // Slide the analysis window by one hop.
        Array.Copy(_frame, HopSize, _frame, 0, FftSize - HopSize);
        Array.Copy(_hop, 0, _frame, FftSize - HopSize, HopSize);

        float peak = 0, sumSq = 0;
        for (int i = 0; i < HopSize; i++)
        {
            float s = _hop[i];
            float a = MathF.Abs(s);
            if (a > peak) peak = a;
            sumSq += s * s;
        }
        float peakDb = ToDb(peak * peak);
        float rmsDb = ToDb(sumSq / HopSize);

        for (int i = 0; i < FftSize; i++) _windowed[i] = _frame[i] * _window[i];
        _fft.PowerSpectrum(_windowed, _power);

        for (int b = 0; b < NumBands; b++)
        {
            float sum = 0;
            for (int k = _bandStart[b]; k < _bandEnd[b]; k++) sum += _power[k];
            _bandDb[b] = ToDb(sum / _norm);
        }

        float flatness = SpectralFlatness();
        bool warmingUp = _hopsProcessed <= WarmupHops;

        // Band SNR against the adaptive background, and linear excess energy.
        float maxSnr = 0, excessTotal = 0;
        for (int b = 0; b < NumBands; b++)
        {
            float x = _bandDb[b];
            float noiseCeiling = _background[b] + DeviationMultiplier * _deviation[b];
            float snr = (x < AbsoluteGateDb || warmingUp) ? 0 : MathF.Max(0, x - noiseCeiling);
            _snr[b] = snr;
            if (b != Sub && snr > maxSnr) maxSnr = snr; // sub-bass alone is rarely informative
            float excess = snr > 0 ? DbToPower(x) - DbToPower(noiseCeiling) : 0;
            _excess[b] = MathF.Max(0, excess);
            excessTotal += _excess[b];
        }

        float sens = (float)Math.Clamp(Sensitivity, 0, 1);
        float riseThreshold = 9f - 5f * sens;  // dB jump that counts as an onset
        float snrThreshold = 12f - 7f * sens;  // dB above background that counts as salient

        // Onset strength: largest rise in any band over the last two hops, among salient bands.
        float onset = 0;
        for (int b = 0; b < NumBands; b++)
        {
            if (_snr[b] < 3f) continue;
            float rise = _bandDb[b] - MathF.Min(_prev1[b], _prev2[b]);
            if (rise > onset) onset = rise;
        }

        // Complete a pending onset classification (onset frame plus the frame after it).
        if (_pendingOnset)
        {
            for (int b = 0; b < NumBands; b++) _pendingExcess[b] += _excess[b];
            _pendingPeakDb = MathF.Max(_pendingPeakDb, peakDb);
            _pendingSnrDb = MathF.Max(_pendingSnrDb, maxSnr);
            _pendingFlatness = 0.5f * (_pendingFlatness + flatness);
            ClassifyTransient(snrThreshold);
            _pendingOnset = false;
        }

        if (!warmingUp && onset >= riseThreshold && maxSnr >= snrThreshold
            && time - _lastOnsetTime >= RefractorySeconds)
        {
            _lastOnsetTime = time;
            _pendingOnset = true;
            _pendingTime = time;
            _pendingPeakDb = peakDb;
            _pendingSnrDb = maxSnr;
            _pendingFlatness = flatness;
            Array.Copy(_excess, _pendingExcess, NumBands);
        }

        UpdateVoice(time, excessTotal, flatness, snrThreshold);
        UpdateLoudReference(peakDb);
        UpdateBackground(warmingUp);

        Array.Copy(_prev1, _prev2, NumBands);
        Array.Copy(_bandDb, _prev1, NumBands);

        LastFrame = new AnalysisFrame(time, peakDb, rmsDb, maxSnr, onset, _voiceActivity);
    }

    private void ClassifyTransient(float snrThreshold)
    {
        float total = 0;
        for (int b = 0; b < NumBands; b++) total += _pendingExcess[b];
        if (total <= 0) return;

        float sub = _pendingExcess[Sub] / total;
        float low = _pendingExcess[Low] / total;
        float lowMid = _pendingExcess[LowMid] / total;
        float mid = _pendingExcess[Mid] / total;
        float high = _pendingExcess[High] / total;
        float air = _pendingExcess[Air] / total;

        float body = low + lowMid + mid;
        float bright = mid + high + air;

        // Loudness relative to the loudest recent game sounds, so this works at any game volume.
        float rel = _pendingPeakDb - MathF.Max(_loudRefDb, -30f);
        float loud = Clamp01((rel + 16f) / 10f);   // -16 dB or quieter: 0, -6 dB or louder: 1
        float quiet = Clamp01((-4f - rel) / 10f);  // -14 dB or quieter: 1

        float broadband = 0.5f * Clamp01((sub + high + air - 0.2f) / 0.3f)
                          + 0.5f * Clamp01((_pendingFlatness - 0.2f) / 0.3f);

        float impact = loud * (0.4f + 0.6f * broadband);
        float footstep = Clamp01((body - 0.45f) / 0.3f) * quiet * Clamp01(1f - (sub - 0.3f) / 0.3f);
        float utility = Clamp01((bright - 0.45f) / 0.3f) * (1f - 0.6f * loud)
                        * (0.6f + 0.4f * Clamp01((high + air) / 0.35f));

        CueCategory category = CueCategory.Footstep;
        float best = footstep;
        if (utility > best) { best = utility; category = CueCategory.Utility; }
        if (impact > best) { best = impact; category = CueCategory.Impact; }

        // Rhythm: footsteps repeat every 0.2â€“0.9 s. Track foot-like onsets and reward cadence.
        if (footstep > 0.2f)
        {
            bool rhythmic = false;
            for (int i = 0; i < Math.Min(_footstepCount, _footstepTimes.Length); i++)
            {
                double dt = _pendingTime - _footstepTimes[i];
                if (dt is >= 0.18 and <= 0.9) { rhythmic = true; break; }
            }

            _footstepTimes[_footstepCount % _footstepTimes.Length] = _pendingTime;
            _footstepCount++;

            if (rhythmic)
            {
                float boosted = MathF.Min(1f, footstep * 1.3f + 0.1f);
                if (boosted > best) { best = boosted; category = CueCategory.Footstep; }
                else if (category == CueCategory.Footstep) best = boosted;
            }
        }

        float snrFactor = Math.Clamp((_pendingSnrDb - snrThreshold) / 15f + 0.5f, 0.5f, 1f);
        float confidence = best * snrFactor;
        if (confidence < 0.1f) return;

        CueDetected?.Invoke(new CueDetection(category, confidence, _pendingPeakDb, _pendingSnrDb, _pendingTime));
    }

    private void UpdateVoice(double time, float excessTotal, float flatness, float snrThreshold)
    {
        bool voiceFrame = false;
        if (excessTotal > 0)
        {
            float share = (0.5f * _excess[Low] + _excess[LowMid] + _excess[Mid]) / excessTotal;
            float speechSnr = MathF.Max(_snr[LowMid], _snr[Mid]);
            voiceFrame = share >= 0.65f && speechSnr >= snrThreshold - 2f && flatness < 0.35f;
        }

        _voiceActivity += ((voiceFrame ? 1f : 0f) - _voiceActivity) * _voiceAlpha;

        if (_voiceActivity > 0.6f && time - _lastVoiceEmit >= VoiceEmitIntervalSeconds)
        {
            _lastVoiceEmit = time;
            float snr = MathF.Max(_snr[LowMid], _snr[Mid]);
            CueDetected?.Invoke(new CueDetection(CueCategory.Voice, Clamp01(_voiceActivity), LastFrame.PeakDb, snr, time));
        }
    }

    private void UpdateLoudReference(float peakDb)
    {
        if (peakDb > _loudRefDb)
            _loudRefDb += (peakDb - _loudRefDb) * 0.5f;
        else
            _loudRefDb = MathF.Max(-60f, _loudRefDb - LoudRefDecayDbPerSecond * (float)_hopSeconds);
    }

    private void UpdateBackground(bool warmingUp)
    {
        for (int b = 0; b < NumBands; b++)
        {
            float x = MathF.Max(_bandDb[b], -120f);
            float bg = _background[b];
            float dev = _deviation[b];
            if (warmingUp)
            {
                if (_hopsProcessed == 1) { _background[b] = x; continue; }
                _deviation[b] = dev + (MathF.Abs(x - bg) - dev) * 0.2f;
                _background[b] = bg + (x - bg) * 0.2f;
                continue;
            }

            // Mean-and-spread tracker: ordinary fluctuation updates both; a real sound (well above
            // the spread) barely moves the background, so it keeps standing out while it lasts.
            float diff = x - bg;
            bool isEvent = diff > DeviationMultiplier * dev + 3f;
            float alpha = diff < 0 ? _bgFallAlpha : isEvent ? _bgEventRiseAlpha : _bgNoiseRiseAlpha;
            _background[b] = bg + diff * alpha;
            if (!isEvent)
                _deviation[b] = Math.Clamp(dev + (MathF.Abs(diff) - dev) * _deviationAlpha, 0.5f, 12f);
        }
    }

    private float SpectralFlatness()
    {
        double logSum = 0, sum = 0;
        int n = 0;
        for (int k = _flatStart; k < _flatEnd; k++)
        {
            double p = _power[k] + 1e-12;
            logSum += Math.Log(p);
            sum += p;
            n++;
        }
        if (n == 0 || sum <= n * 1e-12 * 1.0001) return 1f;
        return (float)(Math.Exp(logSum / n) / (sum / n));
    }

    private static float ToDb(float power) => 10f * MathF.Log10(power + 1e-12f);
    private static float DbToPower(float db) => MathF.Pow(10f, db / 10f);
    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
