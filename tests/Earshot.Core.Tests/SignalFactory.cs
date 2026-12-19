namespace Earshot.Core.Tests;

/// <summary>Builds synthetic game-like audio (mono, 48 kHz) for analyzer tests.</summary>
internal sealed class SignalFactory
{
    public const int Rate = 48000;
    private readonly Random _random;

    public SignalFactory(int seed = 1234) => _random = new Random(seed);

    public static float FromDb(double db) => (float)Math.Pow(10, db / 20);

    public float[] Silence(double seconds) => new float[(int)(seconds * Rate)];

    /// <summary>Low, steady, slightly low-passed noise like a game's ambience bed.</summary>
    public void AddAmbience(float[] buffer, double levelDb)
    {
        float amp = FromDb(levelDb) * 1.7f;
        float state = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            state += 0.3f * (Noise() - state);
            buffer[i] += state * amp;
        }
    }

    /// <summary>A footstep: band-limited noise burst (thud plus scuff) with a fast decay.</summary>
    public void AddFootstep(float[] buffer, double atSeconds, double peakDb)
    {
        var body = new Biquad(Biquad.BandPass(Rate, 450, 0.9));
        var scuff = new Biquad(Biquad.BandPass(Rate, 1800, 1.2));
        int start = (int)(atSeconds * Rate);
        int length = (int)(0.09 * Rate);
        float amp = FromDb(peakDb) * 2.5f;
        for (int i = 0; i < length && start + i < buffer.Length; i++)
        {
            float env = MathF.Exp(-i / (0.018f * Rate)) * MathF.Min(1, i / (0.002f * Rate));
            float n = Noise();
            buffer[start + i] += amp * env * (body.Process(n) + 0.5f * scuff.Process(Noise()));
        }
    }

    /// <summary>A gunshot/explosion: loud broadband burst with sub energy.</summary>
    public void AddImpact(float[] buffer, double atSeconds, double peakDb)
    {
        int start = (int)(atSeconds * Rate);
        int length = (int)(0.25 * Rate);
        float amp = FromDb(peakDb);
        for (int i = 0; i < length && start + i < buffer.Length; i++)
        {
            float t = (float)i / Rate;
            float env = MathF.Exp(-t / 0.05f);
            float boom = MathF.Sin(2 * MathF.PI * 60 * t) * MathF.Exp(-t / 0.12f);
            buffer[start + i] += amp * (0.6f * env * Noise() + 0.4f * boom);
        }
    }

    /// <summary>Speech-like sound: harmonic series with syllable-rate amplitude modulation.</summary>
    public void AddVoice(float[] buffer, double atSeconds, double durationSeconds, double levelDb)
    {
        int start = (int)(atSeconds * Rate);
        int length = (int)(durationSeconds * Rate);
        float amp = FromDb(levelDb);
        double phase = 0;
        for (int i = 0; i < length && start + i < buffer.Length; i++)
        {
            double t = (double)i / Rate;
            double f0 = 160 + 20 * Math.Sin(2 * Math.PI * 1.3 * t);
            phase += 2 * Math.PI * f0 / Rate;
            double s = 0;
            for (int h = 1; h <= 18; h++)
            {
                double formant = Math.Exp(-Math.Pow((h * f0 - 700) / 600, 2)) + 0.6 * Math.Exp(-Math.Pow((h * f0 - 1600) / 500, 2));
                s += formant * Math.Sin(h * phase) / h;
            }
            double syllable = 0.6 + 0.4 * Math.Sin(2 * Math.PI * 4 * t);
            buffer[start + i] += (float)(amp * syllable * s);
        }
    }

    private float Noise() => (float)(_random.NextDouble() * 2 - 1);

    private sealed class Biquad
    {
        private readonly (float b0, float b1, float b2, float a1, float a2) _c;
        private float _x1, _x2, _y1, _y2;

        public Biquad((float, float, float, float, float) coefficients) => _c = coefficients;

        public static (float, float, float, float, float) BandPass(int rate, double freq, double q)
        {
            double w0 = 2 * Math.PI * freq / rate;
            double alpha = Math.Sin(w0) / (2 * q);
            double a0 = 1 + alpha;
            return ((float)(alpha / a0), 0, (float)(-alpha / a0), (float)(-2 * Math.Cos(w0) / a0), (float)((1 - alpha) / a0));
        }

        public float Process(float x)
        {
            float y = _c.b0 * x + _c.b1 * _x1 + _c.b2 * _x2 - _c.a1 * _y1 - _c.a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            return y;
        }
    }
}
