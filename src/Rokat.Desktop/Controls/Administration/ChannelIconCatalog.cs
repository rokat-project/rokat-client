using System.Text.RegularExpressions;
using Lucide.Avalonia;

namespace Rokat.Desktop.Controls.Administration;

/// <summary>Describes a selectable Lucide glyph and the searchable label shown in the channel editor.</summary>
public sealed record ChannelIconChoice(string Key, LucideIconKind Kind, string DisplayName, string SearchName);

/// <summary>Provides the Lucide glyph catalog used by channel settings.</summary>
public static partial class ChannelIconCatalog
{
    /// <summary>Gets the alphabetically sorted, cached choices for the icon picker.</summary>
    public static IReadOnlyList<ChannelIconChoice> Choices => ChoiceCache.AllChoices;

    /// <summary>Looks up a package icon key, returning false for missing or unknown values.</summary>
    public static bool TryGetKind(string? key, out LucideIconKind kind)
    {
        if (key is not null && Enum.TryParse(key, ignoreCase: false, out kind) &&
            string.Equals(Enum.GetName(kind), key, StringComparison.Ordinal)) return true;

        kind = LucideIconKind.Hash;
        return false;
    }

    /// <summary>Formats a package key for display without building the full selectable catalog.</summary>
    public static string FormatDisplayName(string? key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        var spaced = PascalCaseBoundaryRegex().Replace(key, " ");
        return AcronymBoundaryRegex().Replace(spaced, " ");
    }

    /// <summary>Normalizes an icon name or query so spaces and hyphens do not affect matching.</summary>
    public static string NormalizeSearchText(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    }

    private static class ChoiceCache
    {
        public static IReadOnlyList<ChannelIconChoice> AllChoices { get; } =
            Array.AsReadOnly([.. Enum.GetNames<LucideIconKind>()
                .Select(key => new ChannelIconChoice(
                    key,
                    Enum.Parse<LucideIconKind>(key),
                    FormatDisplayName(key),
                    NormalizeSearchText(key)))
                .OrderBy(choice => choice.Key, StringComparer.OrdinalIgnoreCase)]);
    }

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex PascalCaseBoundaryRegex();

    [GeneratedRegex("(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex AcronymBoundaryRegex();
}
