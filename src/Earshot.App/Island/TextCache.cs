using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Earshot.App.Island;

/// <summary>
/// Reuses <see cref="FormattedText"/> objects between frames. Shaping text is the most expensive
/// part of drawing the island, and its strings change only a few times a second at most.
/// </summary>
internal sealed class TextCache
{
    private readonly Dictionary<(string, double, int, int, uint), FormattedText> _items = new();
    private readonly Typeface[] _faces;
    private readonly Dictionary<uint, Brush> _brushes = new();

    public const int Text = 0;
    public const int TextSemi = 1;
    public const int Display = 2;
    public const int Hero = 3;
    public const int Icons = 4;

    public TextCache()
    {
        _faces = new[]
        {
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            new Typeface(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        };
    }

    public double PixelsPerDip { get; set; } = 1;

    public FormattedText Get(string text, double size, int face, Color color, double maxWidth = 0)
    {
        uint argb = (uint)(color.A << 24 | color.R << 16 | color.G << 8 | color.B);
        var key = (text, size, face, (int)maxWidth, argb);
        if (_items.TryGetValue(key, out var cached)) return cached;
        if (_items.Count > 160) _items.Clear();

        if (!_brushes.TryGetValue(argb, out var brush))
        {
            brush = new SolidColorBrush(color);
            brush.Freeze();
            _brushes[argb] = brush;
        }

        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _faces[face], size, brush, PixelsPerDip)
        {
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1,
        };
        if (maxWidth > 0) ft.MaxTextWidth = maxWidth;
        _items[key] = ft;
        return ft;
    }
}
