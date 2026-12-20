using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Earshot.App.Motion;
using Earshot.App.Services;

namespace Earshot.App.Controls;

/// <summary>
/// The sky above the dashboard: a soft pastel morning in light mode, a deep navy night with stars in
/// dark. The clouds are generated procedurally once per theme (no image assets, nothing to download),
/// on a background thread, into a texture that tiles seamlessly sideways. It drifts very slowly, and
/// only while the window is the one in front; otherwise it is a still picture that costs nothing.
/// </summary>
public sealed class SkyBand : FrameworkElement, IFrameAnimated
{
    // The texture is rendered at modest resolution and scaled up: clouds are soft, so it reads as smooth.
    private const int TexW = 1280, TexH = 320;
    private const double DriftPerSecond = 2.2; // texture px / s
    private const double FrameInterval = 1.0 / 15;

    private static readonly Dictionary<bool, BitmapSource> Cache = new();
    private static readonly Dictionary<bool, Task<BitmapSource>> Pending = new();

    private BitmapSource? _texture;
    private bool _textureDark;
    private double _offset;
    private bool _scheduled;
    private Window? _window;

    public SkyBand()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.Activated += OnWindowChanged;
                _window.Deactivated += OnWindowChanged;
                _window.StateChanged += OnWindowChanged;
            }
            ThemeService.Changed += OnThemeChanged;
            EnsureTexture();
            Wake();
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null)
            {
                _window.Activated -= OnWindowChanged;
                _window.Deactivated -= OnWindowChanged;
                _window.StateChanged -= OnWindowChanged;
            }
            ThemeService.Changed -= OnThemeChanged;
            FrameTicker.Cancel(this);
            _scheduled = false;
        };
        IsVisibleChanged += (_, _) => Wake();
    }

    /// <summary>Test hook: render synchronously (offscreen snapshots have no time to wait).</summary>
    public static bool Synchronous { get; set; }

    private void OnThemeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => { EnsureTexture(); InvalidateVisual(); });
    private void OnWindowChanged(object? sender, EventArgs e) => Wake();

    private bool Live => IsVisible && _window is { IsActive: true } w && w.WindowState != WindowState.Minimized && !ThemeService.ReduceMotion;

    private async void EnsureTexture()
    {
        bool dark = ThemeService.IsDark;
        if (_texture is not null && _textureDark == dark) return;
        if (Cache.TryGetValue(dark, out var cached))
        {
            _texture = cached;
            _textureDark = dark;
            InvalidateVisual();
            return;
        }
        if (Synchronous)
        {
            Cache[dark] = _texture = Generate(dark);
            _textureDark = dark;
            InvalidateVisual();
            return;
        }
        if (!Pending.TryGetValue(dark, out var task)) Pending[dark] = task = Task.Run(() => Generate(dark));
        var bitmap = await task;
        Cache[dark] = bitmap;
        Pending.Remove(dark);
        if (ThemeService.IsDark != dark) return;
        _texture = bitmap;
        _textureDark = dark;
        InvalidateVisual();
    }

    private void Wake()
    {
        if (_scheduled || !Live) return;
        _scheduled = true;
        FrameTicker.RequestAfter(this, FrameInterval);
    }

    bool IFrameAnimated.OnFrame(double dt)
    {
        _scheduled = false;
        if (!Live) return false;
        _offset = (_offset + DriftPerSecond * Math.Max(dt, FrameInterval)) % TexW;
        InvalidateVisual();
        _scheduled = true;
        FrameTicker.RequestAfter(this, FrameInterval);
        return false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 1 || h < 1) return;
        if (_texture is null || _textureDark != ThemeService.IsDark) EnsureTexture();
        if (_texture is null)
        {
            // First frame before the texture is ready: just the sky's gradient.
            var (top, mid, bottom) = SkyColours(ThemeService.IsDark);
            dc.DrawRectangle(new LinearGradientBrush(new GradientStopCollection { new(top, 0), new(mid, 0.55), new(bottom, 1) }, 90), null, new Rect(0, 0, w, h));
            return;
        }
        // Cover the band: scale by height, and widen if a very wide window needs it.
        double scale = Math.Max(h / TexH, w / TexW * 0.75);
        double tile = TexW * scale, th = TexH * scale;
        double y = h - th; // anchor the cloud sea to the bottom
        double x = -(_offset * scale % tile);
        for (; x < w; x += tile)
            dc.DrawImage(_texture, new Rect(x, y, tile + 0.5, th));
    }

    // ---------------------------------------------------------------- generation

    private static (Color Top, Color Mid, Color Bottom) SkyColours(bool dark) => dark
        ? (Color.FromRgb(0x02, 0x04, 0x10), Color.FromRgb(0x06, 0x0C, 0x34), Color.FromRgb(0x0B, 0x18, 0x5C))
        : (Color.FromRgb(0xA8, 0xB6, 0xEE), Color.FromRgb(0xD4, 0xCF, 0xF3), Color.FromRgb(0xF7, 0xE3, 0xE0));

    // Cloud banks from far to near: baseline (fraction of height), puff height, puffs per tile, haze.
    private static readonly (double Base, double Amp, int Period, double Haze)[] Banks =
    {
        (0.50, 0.13, 4, 0.58),
        (0.63, 0.15, 5, 0.36),
        (0.77, 0.16, 6, 0.17),
        (0.93, 0.16, 7, 0.0),
    };

    /// <summary>
    /// Paints the sky: a gradient, a low sun (or moon haze and stars), and a sea of cumulus. Each bank
    /// is a billowy silhouette (rounded puffs, creased between them) with a lit rim that shades with
    /// depth, so nearer banks stand out against the shaded bodies behind them. Tiles seamlessly in x.
    /// </summary>
    internal static BitmapSource Generate(bool dark)
    {
        var pixels = new byte[TexW * TexH * 4];
        var (top, mid, bottom) = SkyColours(dark);
        var noise = new TileNoise(seed: dark ? 71 : 23);

        double sunX = TexW * 0.78, sunY = TexH * 0.46;
        Color sun = dark ? Color.FromRgb(0x1C, 0x2E, 0x92) : Color.FromRgb(0xFF, 0xF3, 0xDC);
        Color rim = dark ? Color.FromRgb(0x4C, 0x60, 0xC8) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        Color rimWarm = dark ? Color.FromRgb(0x6E, 0x82, 0xE2) : Color.FromRgb(0xFF, 0xF4, 0xEA);
        Color body = dark ? Color.FromRgb(0x27, 0x37, 0x92) : Color.FromRgb(0xF1, 0xEC, 0xFA);
        Color bodyWarm = dark ? Color.FromRgb(0x33, 0x45, 0xA8) : Color.FromRgb(0xFA, 0xEA, 0xE8);
        Color shade = dark ? Color.FromRgb(0x10, 0x1A, 0x58) : Color.FromRgb(0xB9, 0xB4, 0xE4);

        // Each bank's silhouette, one height per column.
        var surfaces = new double[Banks.Length][];
        for (int b = 0; b < Banks.Length; b++)
        {
            var (baseline, amp, period, _) = Banks[b];
            var row = surfaces[b] = new double[TexW];
            for (int px = 0; px < TexW; px++)
            {
                double u = px / (double)TexW;
                double billow = Math.Sqrt(noise.Billow(u * period, 3.7 * b + 1.3, period, 3)); // round domes, sharp creases
                double drift = (noise.Fbm(u * 2, 11.1 * b, 2, 2) - 0.5) * 0.08;
                row[px] = (baseline + drift - amp * billow) * TexH;
            }
        }

        var rng = new Random(dark ? 5 : 9);
        for (int py = 0; py < TexH; py++)
        {
            double v = py / (double)TexH;
            var sky = v < 0.55 ? Lerp(top, mid, v / 0.55) : Lerp(mid, bottom, (v - 0.55) / 0.45);
            for (int px = 0; px < TexW; px++)
            {
                double u = px / (double)TexW;
                double dx = Math.Min(Math.Abs(px - sunX), TexW - Math.Abs(px - sunX)) / TexW, dy = (py - sunY) / TexH;
                double glow = Math.Exp(-(dx * dx * 8 + dy * dy * 12)) * (dark ? 0.32 : 0.85);
                var air = Lerp(sky, sun, glow);
                var c = air;
                bool clear = true;

                for (int b = 0; b < Banks.Length; b++)
                {
                    double depth = py - surfaces[b][px]; // texture px below this bank's top
                    if (depth <= -1) continue;
                    clear = false;
                    double alpha = Smooth(-1, dark ? 4 : 2.5, depth); // soft, not cut out
                    double lit = 1 - Smooth(0, dark ? 22 : 18, depth);
                    double deep = Smooth(4, 70, depth);
                    double detail = noise.Fbm(u * Banks[b].Period * 2, v * 4 + b * 5.3, 3, Banks[b].Period * 2) - 0.5;
                    var cloud = Lerp(Lerp(body, bodyWarm, glow), Lerp(rim, rimWarm, glow), lit * (dark ? 0.8 : 0.95));
                    cloud = Lerp(cloud, shade, Math.Clamp(deep * (dark ? 0.75 : 0.55) + detail * 0.35, 0, 1));
                    cloud = Lerp(cloud, air, Banks[b].Haze);
                    c = Lerp(c, cloud, alpha);
                }

                if (clear && dark && v < 0.62)
                {
                    // Stars in the clear sky, fewer near the clouds.
                    double r = rng.NextDouble();
                    if (r > 0.9968)
                    {
                        double bright = Math.Pow(rng.NextDouble(), 2.2) * (1 - v / 0.62);
                        c = Lerp(c, Color.FromRgb(0xE8, 0xEE, 0xFF), Math.Clamp(0.3 + bright, 0, 1));
                    }
                }
                int i = (py * TexW + px) * 4;
                pixels[i] = c.B;
                pixels[i + 1] = c.G;
                pixels[i + 2] = c.R;
                pixels[i + 3] = 255;
            }
        }
        var bitmap = BitmapSource.Create(TexW, TexH, 96, 96, PixelFormats.Bgra32, null, pixels, TexW * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    private static double Smooth(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Value noise that repeats every unit in x (per octave period), so the sky tiles sideways.</summary>
    private sealed class TileNoise
    {
        private readonly int[] _perm = new int[512];

        public TileNoise(int seed)
        {
            var p = Enumerable.Range(0, 256).ToArray();
            var r = new Random(seed);
            for (int i = 255; i > 0; i--) { int j = r.Next(i + 1); (p[i], p[j]) = (p[j], p[i]); }
            for (int i = 0; i < 512; i++) _perm[i] = p[i & 255];
        }

        /// <summary>Smooth noise in 0..1; x wraps every <paramref name="period"/> units (doubling per octave).</summary>
        public double Fbm(double x, double y, int octaves, int period)
        {
            double sum = 0, amp = 0.5, norm = 0;
            for (int o = 0; o < octaves; o++)
            {
                sum += amp * Value(x, y, period);
                norm += amp;
                x *= 2; y *= 2; period *= 2;
                amp *= 0.5;
            }
            return sum / norm;
        }

        /// <summary>Billowy noise in 0..1: rounded humps with sharp creases between them, like cumulus tops.</summary>
        public double Billow(double x, double y, int period, int octaves)
        {
            double sum = 0, amp = 0.5, norm = 0;
            for (int o = 0; o < octaves; o++)
            {
                sum += amp * Math.Abs(2 * Value(x, y, period) - 1);
                norm += amp;
                x *= 2; y *= 2; period *= 2;
                amp *= 0.52;
            }
            return Math.Clamp(sum / norm * 1.6, 0, 1);
        }

        private double Value(double x, double y, int period)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            double sx = fx * fx * (3 - 2 * fx), sy = fy * fy * (3 - 2 * fy);
            int xa = Mod(x0, period), xb = Mod(x0 + 1, period);
            double a = Hash(xa, y0), b = Hash(xb, y0), c = Hash(xa, y0 + 1), d = Hash(xb, y0 + 1);
            return a + (b - a) * sx + (c - a) * sy + (a - b - c + d) * sx * sy;
        }

        private static int Mod(int a, int m) => ((a % m) + m) % m;
        private double Hash(int x, int y) => _perm[(_perm[x & 255] + (y & 255)) & 511] / 255.0;
    }
}
