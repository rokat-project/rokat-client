using System.Globalization;
using System.Text;
using Markdig.Extensions.Emoji;

namespace Rokat.Client.Core.Text;

/// <summary>Shares the chat Markdown aliases and supplies names for newer entries in the local Unicode catalog.</summary>
public static class EmojiShortcodes
{
    private static readonly Dictionary<string, string> Symbols = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);
    private static readonly ILookup<char, KeyValuePair<string, string>> Suggestions;

    static EmojiShortcodes()
    {
        foreach (var (code, value) in EmojiMapping.GetDefaultEmojiShortcodeToUnicode())
        {
            if (EmojiCatalog.FindPresentation(value) is not { } entry) continue;
            var name = code[1..^1];
            Symbols.TryAdd(name, entry.Symbol);
            // Prefer readable labels over synonyms such as +1 and -1 on hover.
            if (!Names.TryGetValue(entry.Symbol, out var existing) || existing[0] is '+' or '-')
                Names[entry.Symbol] = name;
        }

        foreach (var entry in EmojiCatalog.All)
        {
            if (Names.ContainsKey(entry.Symbol)) continue;
            // These CLDR names already denote different sequences in the Markdown dictionary.
            var name = entry.Symbol switch
            {
                "🤵‍♂️" => "tuxedo_man",
                "🪲" => "green_beetle",
                "🥚" => "whole_egg",
                _ => ShortName(entry.Name)
            };
            if (Symbols.TryAdd(name, entry.Symbol)) Names.Add(entry.Symbol, name);
        }

        Suggestions = Symbols.OrderBy(pair => pair.Key.Length).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToLookup(pair => char.ToLowerInvariant(pair.Key[0]));
    }

    public static string? GetSymbol(ReadOnlySpan<char> name) =>
        Symbols.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var symbol) ? symbol : null;

    public static string? GetName(string symbol)
    {
        if (Names.TryGetValue(symbol, out var name)) return name;
        return EmojiCatalog.FindPresentation(symbol) is { } entry ? Names.GetValueOrDefault(entry.Symbol) : null;
    }

    public static IEnumerable<KeyValuePair<string, string>> Find(string prefix, IReadOnlySet<string>? reserved = null)
    {
        if (prefix.Length == 0) return [];
        // A reserved alias must not hide another matching name for the same symbol.
        return Suggestions[char.ToLowerInvariant(prefix[0])]
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                           reserved?.Contains(pair.Key) != true)
            .DistinctBy(pair => pair.Value);
    }

    private static string ShortName(string description)
    {
        var result = new StringBuilder();
        foreach (var ch in description.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch)) result.Append(char.ToLowerInvariant(ch));
            else if (result.Length > 0 && result[^1] != '_' &&
                     char.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) result.Append('_');
        }

        return result.ToString().TrimEnd('_');
    }
}
