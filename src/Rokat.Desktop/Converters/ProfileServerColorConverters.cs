using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Rokat.Desktop.Infrastructure.Appearance;

namespace Rokat.Desktop.Converters;

/// <summary>Creates the profile accent background or contrasting foreground brush for a profile card.</summary>
public sealed class ProfileAccentBrushConverter : IValueConverter
{
    private static readonly Color FallbackAccent = Color.Parse("#6755CA");

    internal static Color ResolveAccent(string? value) =>
        Color.TryParse(value, out var accent) && accent.A == byte.MaxValue ? accent : FallbackAccent;
    private readonly bool _foreground;

    private ProfileAccentBrushConverter(bool foreground) => _foreground = foreground;

    public static ProfileAccentBrushConverter Background { get; } = new(foreground: false);
    public static ProfileAccentBrushConverter Foreground { get; } = new(foreground: true);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var color = ResolveAccent(value as string);
        return new SolidColorBrush(_foreground ? ColorContrast.ForegroundOn(color) : color);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Creates an opaque server cover background or its contrasting foreground brush.</summary>
public sealed class ServerCoverBrushConverter : IValueConverter
{
    private readonly bool _foreground;

    private ServerCoverBrushConverter(bool foreground) => _foreground = foreground;

    public static ServerCoverBrushConverter Background { get; } = new(foreground: false);
    public static ServerCoverBrushConverter Foreground { get; } = new(foreground: true);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var parsed = Color.TryParse(value as string, out var color);
        if (_foreground) return new SolidColorBrush(ColorContrast.ForegroundOn(parsed ? color : Colors.Transparent));
        return parsed && color.A == 255 ? new SolidColorBrush(color) : Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
