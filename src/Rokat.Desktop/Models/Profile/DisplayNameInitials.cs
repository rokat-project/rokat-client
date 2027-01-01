using System.Globalization;

namespace Rokat.Desktop.Models.Profile;

/// <summary>Builds the same Unicode-aware avatar placeholder in chat, voice, forums and profile cards.</summary>
internal static class DisplayNameInitials
{
    public static string FromDisplayName(string displayName)
    {
        var parts = displayName.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? "?"
            : string.Concat(parts.Take(2).Select(part => StringInfo.GetNextTextElement(part))).ToUpperInvariant();
    }
}
