using Avalonia.Media;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Converts desktop color input to the opaque RGB format stored by the client.</summary>
internal static class DesktopColorExtensions
{
    internal static string ToRgbHex(this Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static bool TryNormalizeOpaqueRgbHex(this string? value, out string hex)
    {
        if (Color.TryParse(value, out var color) && color.A == byte.MaxValue)
        {
            hex = color.ToRgbHex();
            return true;
        }

        hex = string.Empty;
        return false;
    }
}
