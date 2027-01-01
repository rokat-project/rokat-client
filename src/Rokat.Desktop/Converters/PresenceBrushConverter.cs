using System.Globalization;
using Avalonia.Data.Converters;
using Rokat.Desktop.Infrastructure.Appearance;

namespace Rokat.Desktop.Converters;

/// <summary>Resolves a presence status to the cached brush used by profile and session indicators.</summary>
public sealed class PresenceBrushConverter : IValueConverter
{
    public static PresenceBrushConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is PresenceStatus status
            ? PresencePresentation.Brush(status)
            : PresencePresentation.Brush(PresenceStatus.Offline);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
