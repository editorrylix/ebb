using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Earshot.App.Controls;

/// <summary>Visible when the bound value's string equals the parameter, or one of "A|B" (page switching).</summary>
public sealed class EqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        EqualsToBoolConverter.Matches(value, parameter) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// True when the bound value's string equals the parameter, or one of "A|B"; setting true writes the
/// parameter (its first choice) back.
/// </summary>
public sealed class EqualsToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Matches(value, parameter);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && parameter?.ToString() is { } p ? p.Split('|')[0] : Binding.DoNothing;

    internal static bool Matches(object? value, object? parameter)
    {
        string? v = value?.ToString(), p = parameter?.ToString();
        if (v is null || p is null) return false;
        if (!p.Contains('|')) return string.Equals(v, p, StringComparison.Ordinal);
        foreach (var part in p.Split('|'))
            if (string.Equals(v, part, StringComparison.Ordinal)) return true;
        return false;
    }
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Multiplies a 0..1 value by the parameter (a pixel width) for simple bars.</summary>
public sealed class FractionToWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not double fraction || values[1] is not double width) return 0.0;
        return Math.Max(0, Math.Clamp(fraction, 0, 1) * width);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Uppercases text for Anton headlines (Avuna sets display type in caps).</summary>
public sealed class UpperCaseConverter : IValueConverter
{
    public static readonly UpperCaseConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString()?.ToUpper(culture) ?? "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
