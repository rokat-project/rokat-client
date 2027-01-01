using System.Collections.ObjectModel;

namespace Rokat.Client.Core.Text;

public enum EmojiCategory
{
    All,
    Recent,
    Smileys,
    People,
    Animals,
    Food,
    Activities,
    Travel,
    Objects,
    Symbols,
    Flags,
    Server
}

public sealed record EmojiEntry(
    string Symbol,
    EmojiCategory Category,
    string Name,
    string Keywords);

/// <summary>Resolves local emoji metadata while preserving the exact Unicode sequence supplied by a server.</summary>
public static partial class EmojiCatalog
{
    private static readonly ReadOnlyCollection<EmojiEntry> Entries = Array.AsReadOnly([.. Data
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.TrimEnd('\r').Split('\t'))
        .Select(fields => new EmojiEntry(fields[0], Enum.Parse<EmojiCategory>(fields[1]), fields[2], fields[3]))]);

    private static readonly Dictionary<string, EmojiEntry> BySymbol =
        Entries.ToDictionary(entry => entry.Symbol, StringComparer.Ordinal);

    private static readonly Dictionary<string, EmojiEntry> ByPresentation = Entries
        .GroupBy(entry => WithoutPresentationSelector(entry.Symbol), StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    public static IReadOnlyList<EmojiEntry> All => Entries;

    internal static bool ContainsSymbol(string symbol)
    {
        return BySymbol.ContainsKey(symbol);
    }

    /// <summary>Recognizes one catalog emoji, including presentation selectors and skin-tone variants.</summary>
    public static bool IsEmoji(ReadOnlySpan<char> symbol) => FindPresentation(symbol) is not null;

    internal static EmojiEntry? FindPresentation(ReadOnlySpan<char> symbol)
    {
        if (symbol.IsEmpty || symbol.Length > 128) return null;

        Span<char> normalized = stackalloc char[symbol.Length];
        var length = 0;
        foreach (var rune in symbol.EnumerateRunes())
            if (rune.Value != 0xFE0F && rune.Value is not (>= 0x1F3FB and <= 0x1F3FF))
                length += rune.EncodeToUtf16(normalized[length..]);

        return ByPresentation.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(normalized[..length], out var entry)
            ? entry
            : null;
    }

    public static EmojiEntry Resolve(string symbol)
    {
        if (BySymbol.TryGetValue(symbol, out var exact)) return exact;
        return ByPresentation.TryGetValue(WithoutPresentationSelector(symbol), out var known)
            ? known with { Symbol = symbol }
            : new EmojiEntry(symbol, EmojiCategory.Server, symbol, string.Empty);
    }

    private static string WithoutPresentationSelector(string symbol)
    {
        return symbol.Replace("\uFE0F", string.Empty, StringComparison.Ordinal);
    }
}
