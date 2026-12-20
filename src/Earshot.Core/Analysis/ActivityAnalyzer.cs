namespace Earshot.Core.Analysis;

/// <summary>What an <see cref="ActivityAnalyzer"/> heard in the latest 20 ms frame.</summary>
/// <param name="LevelDb">Peak level of the frame, dBFS.</param>
/// <param name="Activity">0..1: how surely the app is playing sound worth hearing (sustained, above its own floor).</param>
/// <param name="Speech">0..1: how surely that sound is someone talking.</param>
public readonly record struct ActivityFrame(double Time, float LevelDb, float Activity, float Speech);

/// <summary>
/// Hears whether an app is making sound that matters, and whether it is speech. Used for the app in
/// front (Focus mode) and for call apps (Calls mode), where the question is "is something playing /
/// is someone talking", not which game cue it was.
/// </summary>
/// <remarks>
/// Per 20 ms frame: level against an adaptive noise floor (so a constant hum never counts), voicing
/// from normalised autocorrelation of a 16 kHz downmix over 75-400 Hz pitch lags, and the syllabic
/// rhythm of the level over the last ~0.5 s. Speech is voiced in bursts with dips between syllables;
/// music is voiced continuously with a steady level, so it scores high activity but low speech.
/// Not thread-safe: call <see cref="Process"/> from the capture thread.
/// </remarks>
public sealed class ActivityAnalyzer
{
    private const int Rate = 16000;           // analysis rate after decimation
    private const int FrameSamples = 320;     // 20 ms
    private const int PitchWindow = 480;      // 30 ms of history for pitch
    private const int MinLag = Rate / 400;    // 400 Hz
    private const int MaxLag = Rate / 75;     // 75 Hz
    private const int RhythmFrames = 25;      // 0.5 s
    private const float GateDb = -60f;

    private readonly int _decimate;
    private readonly float[] _ring = new float[PitchWindow + MaxLag];
    private readonly float[] _history = new float[PitchWindow + MaxLag]; // _ring unrolled, oldest first
    private int _ringPos;
    private readonly float[] _levels = new float[RhythmFrames];
    private readonly bool[] _voiced = new bool[RhythmFrames];
    private double _accumulator;
    private int _accumulated;
    private int _frameFill;
    private float _framePeak;
    private double _frameEnergy;
    private long _frames;
    private float _floorDb = -90f;
    private float _activity;
    private float _speech;
    private float _sustain;

    public ActivityAnalyzer(int sampleRate = 48000)
    {
        _decimate = Math.Max(1, (int)Math.Round(sampleRate / (double)Rate));
        SecondsPerFrame = FrameSamples / (double)Rate;
    }

    public double SecondsPerFrame { get; }

    /// <summary>0 = only clear, sustained sound counts; 1 = faint sound counts too. Default 0.5.</summary>
    public double Sensitivity { get; set; } = 0.5;

    public ActivityFrame LastFrame { get; private set; }

    /// <summary>Raised once per analysed frame (every 20 ms) on the calling thread.</summary>
    public event Action<ActivityFrame>? Frame;

    private double _time;

    public void Process(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels < 1) return;
        for (int i = 0; i + channels <= interleaved.Length; i += channels)
        {
            float mono = 0;
            for (int c = 0; c < channels; c++) mono += interleaved[i + c];
            mono /= channels;

            // Box-filter decimation: cheap and good enough below 4 kHz, which is all pitch needs.
            _accumulator += mono;
            if (++_accumulated < _decimate) continue;
            float s = (float)(_accumulator / _accumulated);
            _accumulator = 0;
            _accumulated = 0;
            Push(s);
        }
    }

    private void Push(float s)
    {
        _ring[_ringPos] = s;
        if (++_ringPos == _ring.Length) _ringPos = 0;
        float a = MathF.Abs(s);
        if (a > _framePeak) _framePeak = a;
        _frameEnergy += s * s;
        if (++_frameFill < FrameSamples) return;
        EndFrame();
    }

    private void EndFrame()
    {
        int tail = _ring.Length - _ringPos;
        Array.Copy(_ring, _ringPos, _history, 0, tail);
        Array.Copy(_ring, 0, _history, tail, _ringPos);
        float rms = (float)Math.Sqrt(_frameEnergy / FrameSamples);
        float levelDb = 20f * MathF.Log10(MathF.Max(_framePeak, 1e-6f));
        float rmsDb = 20f * MathF.Log10(MathF.Max(rms, 1e-6f));
        _frameFill = 0;
        _framePeak = 0;
        _frameEnergy = 0;
        _frames++;
        _time += SecondsPerFrame;

        // Noise floor: drops at once, creeps up slowly, so steady background (fans, hiss) is learned.
        if (rmsDb < _floorDb) _floorDb = rmsDb;
        else _floorDb += (rmsDb - _floorDb) * 0.004f;
        _floorDb = Math.Clamp(_floorDb, -100f, -20f);

        float sens = (float)Math.Clamp(Sensitivity, 0, 1);
        float margin = 12f - 6f * sens;
        bool loud = rmsDb > GateDb + 10f * (1 - sens) && rmsDb > _floorDb + margin;

        bool voiced = loud && Voiced();
        int slot = (int)(_frames % RhythmFrames);
        _levels[slot] = rmsDb;
        _voiced[slot] = voiced;

        // Activity: needs ~150 ms of sound to rise (a click or notification shouldn't move the music).
        _sustain = loud ? MathF.Min(1f, _sustain + 0.14f) : MathF.Max(0f, _sustain - 0.05f);
        float targetActivity = _sustain >= 1f ? 1f : _sustain * 0.6f;
        _activity += (targetActivity - _activity) * (targetActivity > _activity ? 0.35f : 0.08f);

        float targetSpeech = _frames >= RhythmFrames ? SpeechScore() : 0f;
        _speech += (targetSpeech - _speech) * (targetSpeech > _speech ? 0.3f : 0.06f);

        LastFrame = new ActivityFrame(_time, levelDb, _activity, MathF.Min(_speech, _activity + 0.1f));
        Frame?.Invoke(LastFrame);
    }

    /// <summary>Normalised autocorrelation peak over speech pitch lags.</summary>
    private bool Voiced()
    {
        int start = _history.Length - PitchWindow;
        double energy0 = 0;
        for (int i = start; i < _history.Length; i++) energy0 += _history[i] * _history[i];
        if (energy0 < 1e-7) return false;

        double best = 0;
        for (int lag = MinLag; lag <= MaxLag; lag += lag < 80 ? 1 : 2)
        {
            double sum = 0, energyL = 0;
            for (int i = start; i < _history.Length; i++)
            {
                float x = _history[i - lag];
                sum += _history[i] * x;
                energyL += x * x;
            }
            double r = sum / Math.Sqrt(energy0 * energyL + 1e-12);
            if (r > best) best = r;
        }
        return best > 0.55;
    }

    /// <summary>
    /// Speech: voiced roughly 30-85% of the time with syllable-rate dips in level. Music is voiced
    /// nearly always and steady; noise and effects are rarely voiced.
    /// </summary>
    private float SpeechScore()
    {
        int voicedCount = 0, loudCount = 0;
        float mean = 0;
        for (int i = 0; i < RhythmFrames; i++)
        {
            if (_voiced[i]) voicedCount++;
            if (_levels[i] > _floorDb + 6f) loudCount++;
            mean += _levels[i];
        }
        if (loudCount < 5) return 0;
        mean /= RhythmFrames;
        float spread = 0;
        for (int i = 0; i < RhythmFrames; i++) spread += MathF.Abs(_levels[i] - mean);
        spread /= RhythmFrames;

        float voicedRatio = voicedCount / (float)RhythmFrames;
        float voicing = voicedRatio < 0.2f ? voicedRatio / 0.2f : voicedRatio > 0.9f ? MathF.Max(0, 1 - (voicedRatio - 0.9f) / 0.1f) : 1f;
        float rhythm = Math.Clamp((spread - 2.5f) / 5f, 0f, 1f); // dB of syllabic level movement
        return voicing * (0.35f + 0.65f * rhythm);
    }
}
