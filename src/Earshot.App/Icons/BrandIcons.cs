using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Icons;

/// <summary>
/// Brand tiles for music apps and games that aren't installed (or whose icon can't be read): the
/// brand's own glyph in white on its colour, like an app icon. Real executable icons still win.
/// </summary>
internal static partial class BrandIcons
{
    // Only a game's own mark identifies it; a publisher or store logo would mislead.
    private static readonly HashSet<string> NotTheGame = new(StringComparer.OrdinalIgnoreCase)
    {
        "r6", "overwatch", "halo", "destiny2", "helldivers2", "apex", "warzone", "bf2042", "hunt", "rust",
        "dayz", "arma3", "rocketleague", "cyberpunk", "bg3", "thefinals",
    };

    // Simple Icons colours that are black or missing get a recognisable brand colour instead.
    private static readonly Dictionary<string, string> ColourFix = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amazon music"] = "25D1DA", ["msedge"] = "0C7CD5", ["minecraft"] = "3C8527", ["tidal"] = "000000",
        ["cs2"] = "DE9B35", ["fortnite"] = "313131", ["steam"] = "1B2838",
    };

    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A brand tile for the first key that has one (process names, game ids), or null.</summary>
    public static ImageSource? Tile(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                if (cached is not null) return cached;
                continue;
            }
            var tile = Build(key);
            Cache[key] = tile;
            if (tile is not null) return tile;
        }
        return null;
    }

    private static ImageSource? Build(string key)
    {
        if (NotTheGame.Contains(key) || !Data.TryGetValue(key, out var entry)) return null;
        try
        {
            string hex = ColourFix.TryGetValue(key, out var fix) ? fix : entry.Hex;
            var colour = Color.FromRgb(
                byte.Parse(hex[..2], NumberStyles.HexNumber),
                byte.Parse(hex[2..4], NumberStyles.HexNumber),
                byte.Parse(hex[4..6], NumberStyles.HexNumber));
            // Near-black brands sit on a soft charcoal so the tile still reads on dark backgrounds.
            if (colour.R + colour.G + colour.B < 60) colour = Color.FromRgb(0x24, 0x24, 0x27);

            var glyph = Geometry.Parse(entry.Path).Clone(); // Parse hands back a frozen geometry
            var bounds = glyph.Bounds;
            double scale = 14.0 / Math.Max(bounds.Width, bounds.Height);
            var transform = new TransformGroup();
            transform.Children.Add(new TranslateTransform(-bounds.Left - bounds.Width / 2, -bounds.Top - bounds.Height / 2));
            transform.Children.Add(new ScaleTransform(scale, scale));
            transform.Children.Add(new TranslateTransform(12, 12));
            glyph.Transform = transform;

            var top = Color.FromArgb(255, (byte)Math.Min(255, colour.R + 26), (byte)Math.Min(255, colour.G + 26), (byte)Math.Min(255, colour.B + 26));
            var background = new LinearGradientBrush(top, colour, 90);
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(background, null, new RectangleGeometry(new Rect(0, 0, 24, 24), 5.5, 5.5)));
            group.Children.Add(new GeometryDrawing(Brushes.White, null, glyph));
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Lucide stroke icons as frozen geometries (24x24 design grid).</summary>
public static class IconGeometry
{
    private static readonly Dictionary<string, Geometry> Cache = new();

    public static Geometry Get(string pathData)
    {
        if (Cache.TryGetValue(pathData, out var g)) return g;
        g = Geometry.Parse(pathData);
        g.Freeze();
        Cache[pathData] = g;
        return g;
    }

    /// <summary>Draws a Lucide icon centred at <paramref name="center"/>, <paramref name="size"/> px across.</summary>
    public static void Draw(DrawingContext dc, string pathData, Point center, double size, Brush stroke, double strokeWidth = 2)
    {
        double s = size / 24;
        dc.PushTransform(new MatrixTransform(s, 0, 0, s, center.X - size / 2, center.Y - size / 2));
        dc.DrawGeometry(null, PenFor(stroke, strokeWidth), Get(pathData));
        dc.Pop();
    }

    /// <summary>Draws a Lucide icon filled and stroked in one colour: solid media glyphs like play and skip.</summary>
    public static void Fill(DrawingContext dc, string pathData, Point center, double size, Brush brush)
    {
        double s = size / 24;
        dc.PushTransform(new MatrixTransform(s, 0, 0, s, center.X - size / 2, center.Y - size / 2));
        dc.DrawGeometry(brush, PenFor(brush, 2), Get(pathData));
        dc.Pop();
    }

    private static readonly Dictionary<(Brush, double), Pen> Pens = new();

    private static Pen PenFor(Brush brush, double width)
    {
        if (Pens.TryGetValue((brush, width), out var p)) return p;
        if (Pens.Count > 256) Pens.Clear();
        p = new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        Pens[(brush, width)] = p;
        return p;
    }
}
