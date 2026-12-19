using Earshot.Core.Analysis;

namespace Earshot.Core.Tests;

public class FftTests
{
    [Fact]
    public void SinePeaksAtExpectedBin()
    {
        const int n = 1024;
        var fft = new Fft(n);
        var input = new float[n];
        for (int i = 0; i < n; i++) input[i] = MathF.Sin(2 * MathF.PI * 37 * i / n);
        var power = new float[n / 2 + 1];

        fft.PowerSpectrum(input, power);

        int peak = Array.IndexOf(power, power.Max());
        Assert.Equal(37, peak);
        Assert.Equal(n * n / 4f, power[37], n * n / 400f); // (A*N/2)^2 for a rectangular window
    }
}
