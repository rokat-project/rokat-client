using System.Globalization;
using Avalonia.Data.Converters;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Converters;

/// <summary>Determines whether presentation text has content without converting its description to a string.</summary>
public sealed class TextValuePresenceConverter : IValueConverter
{
    public static TextValuePresenceConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            TextValue text => !TextValue.IsEmpty(text),
            string text => !string.IsNullOrWhiteSpace(text),
            _ => false
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
