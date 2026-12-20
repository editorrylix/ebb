using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Earshot.App.Motion;

namespace Earshot.App.Island;

/// <summary>
/// The dashboard growing out of the island. A short-lived transparent window draws the black pill
/// stretching into the dashboard's frame (horizontal edges lead, vertical ones follow, corners relax
/// from a capsule to the window's 8 px), cross-fading into a snapshot of the dashboard. When it lands
/// the real window appears exactly underneath, and this one goes away.
/// </summary>
public sealed class MorphWindow : Window
{
    private readonly MorphSurface _surface;

    private MorphWindow(Rect from, Rect to, ImageSource? snapshot, Color end, Action landed)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;

        var bounds = Rect.Union(from, to);
        bounds.Inflate(28, 28);
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;

        from.Offset(-bounds.Left, -bounds.Top);
        to.Offset(-bounds.Left, -bounds.Top);
        _surface = new MorphSurface(from, to, snapshot, end, landed);
        Content = _surface;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x80 | 0x20 | 0x8000000); // tool window, click-through, no-activate
        };
    }

    /// <summary>Plays the morph from <paramref name="from"/> to <paramref name="to"/> (screen DIPs).</summary>
    public static void Play(Rect from, Rect to, ImageSource? snapshot, Color end, Action landed, bool reduceMotion)
    {
        if (reduceMotion)
        {
            landed();
            return;
        }
        MorphWindow? window = null;
        window = new MorphWindow(from, to, snapshot, end, () =>
        {
            landed();
            // Give the real window a couple of frames to paint before uncovering it.
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                window?.Close();
            };
            timer.Start();
        });
        window.Show();
    }

    /// <summary>Renders a window's content as it would appear at <paramref name="size"/>, for the morph.</summary>
    public static ImageSource? Snapshot(Window window, Size size)
    {
        try
        {
            if (window.Content is not FrameworkElement root) return null;
            if (root.ActualWidth < 1 || Math.Abs(root.ActualWidth - size.Width) > 2 || Math.Abs(root.ActualHeight - size.Height) > 2)
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
            }
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            if (scale <= 0) scale = 1;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(size));
            bitmap.Render(background);
            bitmap.Render(root);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class MorphSurface : FrameworkElement, IFrameAnimated
    {
        private readonly Rect _from, _to;
        private readonly ImageSource? _snapshot;
        private readonly Color _end;
        private readonly Action _landed;
        // Width leads, height follows a beat later: the pill visibly stretches, then drops open.
        private readonly Spring _x = new(0.40, 0.86);
        private readonly Spring _y = new(0.50, 0.84);
        private bool _done;

        public MorphSurface(Rect from, Rect to, ImageSource? snapshot, Color end, Action landed)
        {
            _from = from;
            _to = to;
            _snapshot = snapshot;
            _end = end;
            _landed = landed;
            _x.Precision = _y.Precision = 0.0015;
            Loaded += (_, _) =>
            {
                _x.Target = 1;
                _y.Target = 1;
                FrameTicker.Request(this);
            };
        }

        bool IFrameAnimated.OnFrame(double dt)
        {
            bool moving = _x.Step(dt) | _y.Step(dt);
            InvalidateVisual();
            // Land as soon as it is visually there; the last fraction of a pixel isn't worth waiting for.
            if (!_done && Math.Abs(_x.Value - 1) < 0.01 && Math.Abs(_y.Value - 1) < 0.01 && Math.Abs(_y.Velocity) < 0.3)
            {
                _done = true;
                _x.Snap(1);
                _y.Snap(1);
                InvalidateVisual();
                _landed();
                return false;
            }
            return moving;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double px = _x.Value, py = _y.Value;
            double left = Lerp(_from.Left, _to.Left, px), right = Lerp(_from.Right, _to.Right, px);
            double top = Lerp(_from.Top, _to.Top, py), bottom = Lerp(_from.Bottom, _to.Bottom, py);
            if (right - left < 1 || bottom - top < 1) return;
            var rect = new Rect(left, top, right - left, bottom - top);
            double startRadius = _from.Height / 2;
            double radius = Lerp(startRadius, 8, Math.Clamp(py * 1.15, 0, 1));
            radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2);

            // Colour: island black into the dashboard background, then the dashboard itself fades in.
            double c = Smooth(Math.Clamp((py - 0.15) / 0.55, 0, 1));
            var fill = Color.FromRgb((byte)(_end.R * c), (byte)(_end.G * c), (byte)(_end.B * c));
            var brush = new SolidColorBrush(fill);
            brush.Freeze();

            // Shadow beneath, growing with the window.
            for (int i = 3; i >= 1; i--)
            {
                var sh = rect;
                sh.Inflate(i * 3, i * 3);
                sh.Offset(0, 4 + i * 2);
                var b = new SolidColorBrush(Color.FromArgb((byte)(22 / i), 0, 0, 0));
                b.Freeze();
                dc.DrawRoundedRectangle(b, null, sh, radius + i * 3, radius + i * 3);
            }
            dc.DrawRoundedRectangle(brush, null, rect, radius, radius);

            double content = Smooth(Math.Clamp((py - 0.45) / 0.5, 0, 1));
            if (_snapshot is not null && content > 0.01)
            {
                dc.PushClip(new RectangleGeometry(rect, radius, radius));
                dc.PushOpacity(content);
                // Uniform scale anchored at the top, like an app zooming open: never squashed.
                double scale = Math.Max(rect.Width / _to.Width, rect.Height / _to.Height);
                double w = _to.Width * scale, h = _to.Height * scale;
                dc.DrawImage(_snapshot, new Rect(rect.Left + (rect.Width - w) / 2, rect.Top, w, h));
                dc.Pop();
                dc.Pop();
            }
        }

        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
        private static double Smooth(double t) => t * t * (3 - 2 * t);
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
