using System.Globalization;

namespace Rokat.Client.Core.Appearance;

/// <summary>Derives accessible accent text and interaction colors without a platform or UI dependency.</summary>
public sealed record ServerAccentPalette(
    string AccentColor,
    string ForegroundColor,
    string HoverColor,
    string PressedColor)
{
    public static bool TryCreate(string? accentColor, out ServerAccentPalette? palette)
    {
        palette = null;
        if (accentColor is not ['#', _, _, _, _, _, _] ||
            !int.TryParse(accentColor.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                out var rgb))
            return false;
        var red = (rgb >> 16) & 255;
        var green = (rgb >> 8) & 255;
        var blue = rgb & 255;
        var luminance = 0.2126 * Linear(red) + 0.7152 * Linear(green) + 0.0722 * Linear(blue);
        var blackContrast = (luminance + 0.05) / 0.05;
        var whiteContrast = 1.05 / (luminance + 0.05);
        var useBlack = blackContrast >= whiteContrast;
        var endpoint = useBlack ? 255 : 0;
        // Move every component away from the chosen foreground so hover and pressed retain its contrast.
        palette = new ServerAccentPalette(accentColor.ToUpperInvariant(), useBlack ? "#000000" : "#FFFFFF",
            Mix(red, green, blue, endpoint, 0.12), Mix(red, green, blue, endpoint, 0.24));
        return true;
    }

    private static string Mix(int red, int green, int blue, int endpoint, double amount)
    {
        return
            $"#{Blend(red, endpoint, amount):X2}{Blend(green, endpoint, amount):X2}{Blend(blue, endpoint, amount):X2}";
    }

    private static int Blend(int component, int endpoint, double amount)
    {
        return (int)Math.Round(component + (endpoint - component) * amount);
    }

    private static double Linear(int component)
    {
        var value = component / 255d;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
