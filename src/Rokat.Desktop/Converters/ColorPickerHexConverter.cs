using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Rokat.Desktop.Infrastructure.Appearance;

namespace Rokat.Desktop.Converters;

/// <summary>Converts an editable color for the picker and writes selections as #RRGGBB.</summary>
public sealed class ColorPickerHexConverter : IValueConverter
{
    private ColorPickerHexConverter() { }

    public static ColorPickerHexConverter Opaque { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string text && Color.TryParse(text, out var color))
            return Color.FromRgb(color.R, color.G, color.B);
        return Color.TryParse(parameter as string, out var fallback) ? fallback : Colors.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Color color
            ? color.ToRgbHex()
            : BindingOperations.DoNothing;
}
