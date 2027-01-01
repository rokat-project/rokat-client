namespace Rokat.Client.Core.Text;

/// <summary>Provides valid emoji categories, search results and recent entries for message and reaction pickers.</summary>
public static class EmojiPickerPolicy
{
    public static bool IsSelectable(string symbol)
    {
        return TextReactionPolicy.IsValidEmoji(symbol);
    }

    public static IReadOnlyList<EmojiEntry> GetItems(EmojiCategory category = EmojiCategory.All, string? search = null,
        IReadOnlyList<string>? recent = null)
    {
        // A server key can only be displayed and selected through its own live catalog.
        var recentEntries = (recent ?? []).Where(symbol =>
                IsSelectable(symbol) && !symbol.StartsWith(":server:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Select(EmojiCatalog.Resolve).ToArray();
        IEnumerable<EmojiEntry> entries = category == EmojiCategory.Recent ? recentEntries : EmojiCatalog.All;
        if (category != EmojiCategory.Recent)
            entries = entries.Concat(recentEntries.Where(entry => !EmojiCatalog.ContainsSymbol(entry.Symbol)));
        if (category is not (EmojiCategory.All or EmojiCategory.Recent))
            entries = entries.Where(entry => entry.Category == category);

        var terms = (search ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length != 0)
            entries = entries.Where(entry => MatchesSearch(entry, terms));
        return (EmojiEntry[])[.. entries];
    }

    public static IReadOnlyList<EmojiCategory> GetCategories(IReadOnlyList<string>? recent = null)
    {
        var available = GetItems(recent: recent);
        return (EmojiCategory[])
        [
            EmojiCategory.All,
            EmojiCategory.Recent,
            .. Enum.GetValues<EmojiCategory>().Where(category =>
                category is not (EmojiCategory.All or EmojiCategory.Recent)
                && available.Any(entry => entry.Category == category))
        ];
    }

    private static bool MatchesSearch(EmojiEntry entry, string[] terms)
    {
        return terms.All(term => entry.Symbol.Contains(term, StringComparison.Ordinal) ||
                                 entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                                 entry.Keywords.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
