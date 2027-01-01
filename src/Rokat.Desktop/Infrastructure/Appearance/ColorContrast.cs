using Avalonia.Media;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Measures text contrast in linear sRGB and selects a readable foreground for profile colors.</summary>
internal static class ColorContrast
{
    public static double Ratio(Color foreground, Color background)
    {
        var alpha = foreground.A / 255d;
        var foregroundLuminance = Luminance(
            foreground.R * alpha + background.R * (1 - alpha),
            foreground.G * alpha + background.G * (1 - alpha),
            foreground.B * alpha + background.B * (1 - alpha));
        var backgroundLuminance = Luminance(background.R, background.G, background.B);
        return (Math.Max(foregroundLuminance, backgroundLuminance) + .05) /
               (Math.Min(foregroundLuminance, backgroundLuminance) + .05);
    }

    public static Color ForegroundOn(Color background)
    {
        return Ratio(Colors.Black, background) >= Ratio(Colors.White, background) ? Colors.Black : Colors.White;
    }

    private static double Luminance(double red, double green, double blue)
    {
        return .2126 * Linear(red) + .7152 * Linear(green) + .0722 * Linear(blue);
    }

    private static double Linear(double component)
    {
        var value = component / 255d;
        return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
    }
}
