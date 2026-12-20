using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Island;

/// <summary>
/// The watery edge shared by the island, the morph and the dashboard rim: a rounded rectangle whose
/// outline ripples. The wave travels around the whole perimeter with a whole number of cycles, so the
/// outline closes seamlessly, and two incommensurate harmonics keep it from looking mechanical.
/// </summary>
public static class Liquid
{
    /// <summary>Distance between outline samples (DIPs). The wave is far longer, so this reads smooth.</summary>
    private const double Step = 3;

    /// <summary>
    /// Adds the rippling outline of <paramref name="rect"/> as one closed figure. Positive
    /// <paramref name="amplitude"/> pushes peaks outward; <paramref name="bias"/> moves the whole edge
    /// (negative = inward), so a rim can be the band between the frame and an inset liquid edge.
    /// </summary>
    public static void AddOutline(StreamGeometryContext ctx, Rect rect, double radius, double amplitude, double phase, double bias = 0, double wavelength = 96)
    {
        radius = Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        double straightW = rect.Width - 2 * radius, straightH = rect.Height - 2 * radius;
        double arc = Math.PI / 2 * radius;
        double perimeter = 2 * straightW + 2 * straightH + 4 * arc;
        if (perimeter < 1)
            return;

        int cycles = Math.Max(2, (int)Math.Round(perimeter / wavelength));
        int n = Math.Max(16, (int)Math.Ceiling(perimeter / Step));
        double k1 = 2 * Math.PI * cycles / perimeter, k2 = 2 * Math.PI * (2 * cycles + 1) / perimeter;

        Point At(double s)
        {
            Locate(rect, radius, straightW, straightH, arc, s, out var p, out var normal);
            double d = bias;
            if (amplitude != 0) d += amplitude * (0.72 * Math.Sin(k1 * s - phase) + 0.28 * Math.Sin(k2 * s + phase * 1.3));
            return new Point(p.X + normal.X * d, p.Y + normal.Y * d);
        }

        ctx.BeginFigure(At(0), true, true);
        var points = new List<Point>(n);
        for (int i = 1; i < n; i++)
            points.Add(At(perimeter * i / n));
        ctx.PolyLineTo(points, true, true);
    }

    /// <summary>A closed rippling outline as a frozen geometry.</summary>
    public static StreamGeometry Outline(Rect rect, double radius, double amplitude, double phase, double bias = 0)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open()) AddOutline(ctx, rect, radius, amplitude, phase, bias);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// The band between a plain rounded frame and a rippling edge inset by <paramref name="depth"/>:
    /// water lapping at the inside of a window.
    /// </summary>
    public static StreamGeometry Rim(Rect frame, double radius, double depth, double amplitude, double phase)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = geometry.Open())
        {
            AddOutline(ctx, frame, radius, 0, 0);
            AddOutline(ctx, frame, radius, amplitude, phase, -depth);
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>Point and outward normal at arc length <paramref name="s"/>, clockwise from the top-left corner's end.</summary>
    private static void Locate(Rect r, double radius, double w, double h, double arc, double s, out Point point, out Vector normal)
    {
        // Top edge
        if (s < w) { point = new Point(r.Left + radius + s, r.Top); normal = new Vector(0, -1); return; }
        s -= w;
        if (s < arc) { Corner(r.Right - radius, r.Top + radius, radius, -Math.PI / 2 + s / Math.Max(radius, 1e-6), out point, out normal); return; }
        s -= arc;
        // Right edge
        if (s < h) { point = new Point(r.Right, r.Top + radius + s); normal = new Vector(1, 0); return; }
        s -= h;
        if (s < arc) { Corner(r.Right - radius, r.Bottom - radius, radius, s / Math.Max(radius, 1e-6), out point, out normal); return; }
        s -= arc;
        // Bottom edge
        if (s < w) { point = new Point(r.Right - radius - s, r.Bottom); normal = new Vector(0, 1); return; }
        s -= w;
        if (s < arc) { Corner(r.Left + radius, r.Bottom - radius, radius, Math.PI / 2 + s / Math.Max(radius, 1e-6), out point, out normal); return; }
        s -= arc;
        // Left edge
        if (s < h) { point = new Point(r.Left, r.Bottom - radius - s); normal = new Vector(-1, 0); return; }
        s -= h;
        Corner(r.Left + radius, r.Top + radius, radius, Math.PI + Math.Min(s, arc) / Math.Max(radius, 1e-6), out point, out normal);
    }

    private static void Corner(double cx, double cy, double radius, double angle, out Point point, out Vector normal)
    {
        normal = new Vector(Math.Cos(angle), Math.Sin(angle));
        point = new Point(cx + normal.X * radius, cy + normal.Y * radius);
    }
}
