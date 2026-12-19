namespace Earshot.Core.Analysis;

/// <summary>Small allocation-free radix-2 FFT for real-time analysis frames.</summary>
internal sealed class Fft
{
    private readonly int _size;
    private readonly int[] _bitReverse;
    private readonly float[] _cos;
    private readonly float[] _sin;
    private readonly float[] _re;
    private readonly float[] _im;

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException("FFT size must be a power of two.", nameof(size));

        _size = size;
        _re = new float[size];
        _im = new float[size];
        _bitReverse = new int[size];
        int bits = (int)Math.Log2(size);
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                r |= ((i >> b) & 1) << (bits - 1 - b);
            _bitReverse[i] = r;
        }

        _cos = new float[size / 2];
        _sin = new float[size / 2];
        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2.0 * Math.PI * i / size;
            _cos[i] = (float)Math.Cos(angle);
            _sin[i] = (float)Math.Sin(angle);
        }
    }

    public int Size => _size;

    /// <summary>
    /// Transforms a real input frame and writes the power spectrum |X[k]|^2 for k = 0..N/2.
    /// </summary>
    public void PowerSpectrum(ReadOnlySpan<float> input, Span<float> power)
    {
        if (input.Length != _size) throw new ArgumentException("Input length must equal FFT size.");
        if (power.Length < _size / 2 + 1) throw new ArgumentException("Power buffer too small.");

        for (int i = 0; i < _size; i++)
        {
            _re[_bitReverse[i]] = input[i];
            _im[i] = 0f;
        }

        for (int len = 2; len <= _size; len <<= 1)
        {
            int half = len >> 1;
            int step = _size / len;
            for (int start = 0; start < _size; start += len)
            {
                for (int k = 0; k < half; k++)
                {
                    float wr = _cos[k * step];
                    float wi = _sin[k * step];
                    int a = start + k;
                    int b = a + half;
                    float tr = _re[b] * wr - _im[b] * wi;
                    float ti = _re[b] * wi + _im[b] * wr;
                    _re[b] = _re[a] - tr;
                    _im[b] = _im[a] - ti;
                    _re[a] += tr;
                    _im[a] += ti;
                }
            }
        }

        for (int k = 0; k <= _size / 2; k++)
            power[k] = _re[k] * _re[k] + _im[k] * _im[k];
    }
}
