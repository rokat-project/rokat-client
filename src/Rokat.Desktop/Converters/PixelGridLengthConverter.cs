using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Rokat.Desktop.Converters;

/// <summary>Converts a saved pixel width to an Avalonia column width and ignores non-pixel widths on resize.</summary>
public sealed class PixelGridLengthConverter : IValueConverter
{
    public static PixelGridLengthConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double pixels ? new GridLength(pixels) : AvaloniaProperty.UnsetValue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is GridLength { IsAbsolute: true } width ? width.Value : BindingOperations.DoNothing;
}
