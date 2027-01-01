using System.Globalization;

namespace Rokat.Desktop.Models.Servers;

/// <summary>Formats a server name for a compact tab without artwork.</summary>
public static class ServerTabInitials
{
    public static string FromName(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        var elements = new StringInfo(text);
        if (elements.LengthInTextElements <= 3) return text.ToUpperInvariant();

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return (words.Length > 1
                ? StringInfo.GetNextTextElement(words[0]) + StringInfo.GetNextTextElement(words[1])
                : elements.SubstringByTextElements(0, 2))
            .ToUpperInvariant();
    }
}
