using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Island;

/// <summary>
/// A small liquid simulation: a row of springs joined to their neighbours, so a disturbance
/// spreads out as ripples and dies away. The water level stands for the music volume and every
/// cue the engine hears drops a ripple in. Gentle ambient swell follows the game's loudness.
/// </summary>
public sealed class WaterSurface
{
    private const int Columns = 56;
    private const double Tension = 90;     // pull back to rest
    private const double Spread = 2600;    // pull toward neighbours (ripple speed)
    private const double Damping = 2.6;    // how quickly ripples die

    private readonly double[] _height = new double[Columns];
    private readonly double[] _velocity = new double[Columns];
    private readonly double[] _scratch = new double[Columns];
    private readonly List<Glow> _glows = new();
    private double _time;
    private double _ambient;
    private double[]? _profile;

    /// <summary>Target loudness of the ambient swell, 0..1.</summary>
    public double AmbientTarget { get; set; }

    public bool IsCalm
    {
        get
        {
            if (_glows.Count > 0 || _ambient > 0.003 || AmbientTarget > 0.003) return false;
            for (int i = 0; i < Columns; i++)
                if (Math.Abs(_height[i]) > 0.0015 || Math.Abs(_velocity[i]) > 0.01) return false;
            return true;
        }
    }

    /// <summary>
    /// Gives the surface a shape: values (0..1, oldest first) set the water level across the width,
    /// so the surface doubles as a history graph. Pass null for a flat level.
    /// </summary>
    public void SetProfile(double[]? levels) => _profile = levels;

    /// <summary>Y of the surface at <paramref name="u"/> (0..1) for the last drawn bounds.</summary>
    public double SurfaceAt(double u, Rect bounds, double level, double amplitude)
    {
        double baseY = bounds.Bottom - Math.Clamp(level, 0, 1) * bounds.Height;
        return SurfaceY(Math.Clamp(u, 0, 1), bounds, baseY, amplitude, 0, 1, 1);
    }

    /// <summary>Drops a ripple at <paramref name="x"/> (0..1) with the given strength (0..1).</summary>
    public void Ripple(double x, double strength, Color tint)
    {
        int center = (int)Math.Round(Math.Clamp(x, 0, 1) * (Columns - 1));
        for (int i = -3; i <= 3; i++)
        {
            int c = center + i;
            if (c < 0 || c >= Columns) continue;
            _velocity[c] -= strength * 2.4 * Math.Exp(-i * i / 3.0);
        }
        _glows.Add(new Glow(x, strength, tint));
        if (_glows.Count > 8) _glows.RemoveAt(0);
    }

    public void Step(double dt)
    {
        dt = Math.Min(dt, 1.0 / 30);
        _time += dt;
        _ambient += (AmbientTarget - _ambient) * (1 - Math.Exp(-dt / 0.35));

        int steps = 3;
        double h = dt / steps;
        for (int s = 0; s < steps; s++)
        {
            for (int i = 0; i < Columns; i++)
            {
                double left = i > 0 ? _height[i - 1] : _height[i];
                double right = i < Columns - 1 ? _height[i + 1] : _height[i];
                double force = -Tension * _height[i] + Spread * (left + right - 2 * _height[i]) / (Columns * 0.5) - Damping * _velocity[i];
                _scratch[i] = force;
            }
            for (int i = 0; i < Columns; i++)
            {
                _velocity[i] += _scratch[i] * h;
                _height[i] += _velocity[i] * h;
            }
        }

        for (int i = _glows.Count - 1; i >= 0; i--)
        {
            var g = _glows[i];
            g.Age += dt;
            if (g.Age > 1.1) _glows.RemoveAt(i);
        }
    }

    /// <summary>
    /// Draws the water inside <paramref name="bounds"/>. <paramref name="level"/> is 0..1 of the
    /// height; <paramref name="amplitude"/> scales wave heights in pixels.
    /// </summary>
    public void Draw(DrawingContext dc, Rect bounds, double level, double amplitude, Brush front, Brush back, Pen highlight)
    {
        if (bounds.Width < 4 || bounds.Height < 4) return;
        double baseY = bounds.Bottom - Math.Clamp(level, 0, 1) * bounds.Height;

        // A softer second layer behind, moving the other way, gives the water depth.
        dc.DrawGeometry(back, null, BuildGeometry(bounds, baseY, amplitude * 0.8, phase: 1.7, direction: -1, closed: true, ripples: 0.6));
        var surface = BuildGeometry(bounds, baseY, amplitude, phase: 0, direction: 1, closed: true, ripples: 1);
        dc.DrawGeometry(front, null, surface);
        dc.DrawGeometry(null, highlight, BuildGeometry(bounds, baseY, amplitude, phase: 0, direction: 1, closed: false, ripples: 1));

        foreach (var g in _glows)
        {
            double t = g.Age / 1.1;
            double alpha = (1 - t) * (1 - t) * 0.9 * Math.Clamp(g.Strength * 1.4, 0.35, 1);
            double x = bounds.Left + g.X * bounds.Width;
            double y = SurfaceY(g.X, bounds, baseY, amplitude, 0, 1, 1);
            double r = 3 + t * 22 * Math.Clamp(g.Strength + 0.4, 0.5, 1.3);
            var brush = new RadialGradientBrush(Color.FromArgb((byte)(alpha * 255), g.Tint.R, g.Tint.G, g.Tint.B),
                Color.FromArgb(0, g.Tint.R, g.Tint.G, g.Tint.B));
            brush.Freeze();
            dc.DrawEllipse(brush, null, new Point(x, y), r, r * 0.55);
        }
    }

    private double SurfaceY(double u, Rect bounds, double baseY, double amplitude, double phase, int direction, double ripples)
    {
        double idx = u * (Columns - 1);
        int i0 = (int)Math.Floor(idx);
        int i1 = Math.Min(Columns - 1, i0 + 1);
        double f = idx - i0;
        double ripple = (_height[i0] * (1 - f) + _height[i1] * f) * ripples;
        double swell = Math.Sin(u * 7.1 + _time * 1.9 * direction + phase) * 0.55
                       + Math.Sin(u * 12.7 - _time * 1.3 * direction + phase * 2) * 0.3
                       + Math.Sin(u * 3.3 + _time * 0.7 + phase) * 0.35;
        double calm = 0.55 + _ambient * 0.75;
        if (_profile is { Length: > 1 } p)
        {
            double pi = u * (p.Length - 1);
            int p0 = (int)Math.Floor(pi);
            int p1 = Math.Min(p.Length - 1, p0 + 1);
            double pf = pi - p0;
            double lvl = p[p0] * (1 - pf) + p[p1] * pf;
            baseY = bounds.Bottom - Math.Clamp(lvl, 0, 1) * bounds.Height;
        }
        return baseY + (swell * calm + ripple * 9) * amplitude;
    }

    private StreamGeometry BuildGeometry(Rect bounds, double baseY, double amplitude, double phase, int direction, bool closed, double ripples)
    {
        const int Segments = 40;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            Point Pt(int k)
            {
                double u = k / (double)Segments;
                return new Point(bounds.Left + u * bounds.Width, SurfaceY(u, bounds, baseY, amplitude, phase, direction, ripples));
            }

            var first = Pt(0);
            if (closed)
            {
                ctx.BeginFigure(new Point(bounds.Left, bounds.Bottom + 1), true, true);
                ctx.LineTo(first, false, false);
            }
            else
            {
                ctx.BeginFigure(first, false, false);
            }

            // Quadratic curves through midpoints give a smooth line without overshoot.
            var prev = first;
            for (int k = 1; k <= Segments; k++)
            {
                var p = Pt(k);
                var mid = new Point((prev.X + p.X) / 2, (prev.Y + p.Y) / 2);
                ctx.QuadraticBezierTo(prev, mid, true, true);
                prev = p;
            }
            ctx.LineTo(prev, true, true);

            if (closed) ctx.LineTo(new Point(bounds.Right, bounds.Bottom + 1), false, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private sealed class Glow
    {
        public Glow(double x, double strength, Color tint)
        {
            X = x;
            Strength = strength;
            Tint = tint;
        }

        public double X { get; }
        public double Strength { get; }
        public Color Tint { get; }
        public double Age { get; set; }
    }
}
