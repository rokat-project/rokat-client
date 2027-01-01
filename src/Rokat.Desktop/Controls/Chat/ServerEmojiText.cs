using System.Globalization;
using System.Text;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Client.Core.Text;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Expands new names as active server IDs first, then as Unicode, without rewriting old content.</summary>
internal static class ServerEmojiText
{
    // Unicode shortcodes include longer CLDR names, single letters and aliases such as +1.
    private const int MaximumNameLength = 64;

    internal static string LimitPaste(string input, int room)
    {
        // Even a one-character result consumes at most one complete shortcode.
        var limit = (room + 1L) * (MaximumNameLength + 2);
        return input.Length > limit ? input[..(int)limit] : input;
    }

    internal readonly record struct Token(int Start, string Key)
    {
        public int End => Start + Key.Length;
    }

    internal static IEnumerable<Token> Tokens(string text)
    {
        const int length = RokatEmojiText.ServerEmojiLength;
        if (!text.Contains(":server:", StringComparison.Ordinal)) yield break;
        var code = ProtectedPositions(text);
        for (var i = 0; i <= text.Length - length; i++)
        {
            if (text[i] != ':' || !RokatEmojiText.IsServerEmoji(text.AsSpan(i, length)) ||
                code?[i] == true) continue;
            yield return new Token(i, text.Substring(i, length));
            i += length - 1;
        }
    }

    internal static string ForClipboard(string text, ServerEmojiCatalogViewModel? catalog) =>
        ForClipboard(text, 0, text.Length, catalog);

    internal static string ForClipboard(string text, int start, int end, ServerEmojiCatalogViewModel? catalog)
    {
        if (catalog is null) return text[start..end];
        var result = new StringBuilder();
        var offset = start;
        foreach (var token in Tokens(text))
        {
            if (token.End <= start || token.Start >= end) continue;
            var item = catalog.FindByKey(token.Key);
            if (item is null) continue;
            if (token.Start > offset) result.Append(text, offset, token.Start - offset);
            result.Append(':').Append(item.Name).Append(':');
            offset = token.End;
        }

        if (offset < end) result.Append(text, offset, end - offset);
        return result.ToString();
    }

    internal static bool TryGetQuery(string text, int caret, out int start, out string query)
    {
        start = caret - 1;
        query = string.Empty;
        if (caret < 2 || caret > text.Length) return false;
        while (start >= 0 && caret - start <= MaximumNameLength && IsNameCharacter(text[start])) start--;
        if (start < 0 || text[start] != ':' || caret - start - 1 is < 1 or > MaximumNameLength ||
            IsTokenPosition(text, start) || IsEscaped(text, start) ||
            ProtectedPositions(text, includeLinks: true)?[start] == true) return false;
        query = text[(start + 1)..caret];
        return true;
    }

    // Resolve only names whose closing colon was entered in this edit, including a pasted suffix.
    internal static IEnumerable<(int Open, int Close)> CompletedNames(string text, int start, int end)
    {
        var protectedPositions = ProtectedPositions(text, includeLinks: true);
        for (var i = 0; i < end; i++)
        {
            if (text[i] != ':') continue;
            if (text.Length - i >= RokatEmojiText.ServerEmojiLength &&
                RokatEmojiText.IsServerEmoji(text.AsSpan(i, RokatEmojiText.ServerEmojiLength)))
            {
                i += RokatEmojiText.ServerEmojiLength - 1;
                continue;
            }

            var close = i + 1;
            while (close < end && IsNameCharacter(text[close])) close++;
            if (close >= end || text[close] != ':' || close - i - 1 is < 1 or > MaximumNameLength) continue;
            if (close >= start && protectedPositions?[i] != true && !IsEscaped(text, i)) yield return (i, close);
            i = close;
        }
    }

    internal static bool TryExpand(string text, int start, int end, ServerEmojiCatalogViewModel? catalog,
        int maxLength, out int replaceStart, out string replacement)
    {
        replaceStart = start;
        replacement = string.Empty;
        var available = maxLength > 0 ? maxLength - text.Length : int.MaxValue;
        // A later Unicode name can free space for an earlier server ID in the same paste.
        List<(int Open, int Close, string Value)>? matches = null;
        foreach (var (open, close) in CompletedNames(text, start, end))
        {
            var name = text.AsSpan(open + 1, close - open - 1);
            var server = catalog?.FindActiveByName(name);
            var value = server?.ReactionKey ?? EmojiShortcodes.GetSymbol(name);
            if (value is null) continue;
            var extra = value.Length - (close + 1 - open);
            if (maxLength > 0 && extra < 0) available -= extra;
            (matches ??= []).Add((open, close, value));
        }

        if (matches is null) return false;
        var offset = replaceStart = Math.Min(start, matches[0].Open);
        var result = new StringBuilder();
        foreach (var (open, close, value) in matches)
        {
            var extra = value.Length - (close + 1 - open);
            if (extra > 0 && extra > available) continue;
            if (extra > 0) available -= extra;
            result.Append(text, offset, open - offset).Append(value);
            offset = close + 1;
        }

        if (offset == replaceStart) return false;
        replacement = result.Append(text, offset, end - offset).ToString();
        if (available < 0)
        {
            // The paste is still too long. Never leave part of a surrogate pair or ZWJ sequence.
            var limit = replacement.Length + available;
            var length = 0;
            while (length < limit)
            {
                var next = length + StringInfo.GetNextTextElementLength(replacement.AsSpan(length));
                if (next > limit) break;
                length = next;
            }
            if (length == 0) return false;
            replacement = replacement[..length];
        }
        return true;
    }

    private static bool IsTokenPosition(string text, int position) =>
        Tokens(text).Any(token => token.Start <= position && position < token.End);

    private static bool IsNameCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '_' or '+' or '-';

    private static bool IsEscaped(string text, int position)
    {
        var escape = position;
        while (escape > 0 && text[escape - 1] == '\\') escape--;
        return (position - escape) % 2 != 0;
    }

    private static bool[]? ProtectedPositions(string text, bool includeLinks = false)
    {
        var links = includeLinks && (text.Contains(']') || text.Contains("://", StringComparison.Ordinal) ||
                                     text.Contains("www.", StringComparison.OrdinalIgnoreCase));
        if (!text.AsSpan().ContainsAny("`~\t<") && !text.Contains("    ", StringComparison.Ordinal) &&
            !links) return null;
        // A long paste can contain thousands of code spans. Check each position in constant time.
        var mask = new bool[text.Length];
        void Protect(SourceSpan span)
        {
            var start = Math.Max(span.Start, 0);
            var end = Math.Min(span.End, text.Length - 1);
            if (end >= start) mask.AsSpan(start, end - start + 1).Fill(true);
        }

        var document = new MarkdownSource(text).Parse();
        foreach (var node in document.Descendants())
            if (node is CodeBlock or CodeInline) Protect(node.Span);
        if (links)
        {
            foreach (var link in document.Descendants<LinkInline>()) Protect(link.UrlSpan);
            foreach (var reference in document.Descendants<LinkReferenceDefinition>()) Protect(reference.UrlSpan);
            foreach (var link in document.Descendants<AutolinkInline>()) Protect(link.Span);
            // Also protect incomplete addresses as the user types, before Markdown recognizes them.
            for (var i = 0; i < text.Length; i++)
            {
                var rest = text.AsSpan(i);
                if (!rest.StartsWith("](") && !rest.StartsWith("://") &&
                    !rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) continue;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not (')' or '>'))
                    mask[i++] = true;
            }
        }
        var hasHtml = text.Contains('<');
        foreach (var block in document.Descendants<ParagraphBlock>())
        {
            var end = Math.Min(block.Span.End, text.Length - 1);
            if (block.Inline is not null && hasHtml)
            {
                var tags = new Stack<(string Tag, int Start)>();
                foreach (var html in block.Inline.Descendants<HtmlInline>())
                {
                    var tag = RokatMarkdownRenderer.InlineTagRegex().Match(html.Tag);
                    var name = tag.Groups[2].Value.ToLowerInvariant();
                    if (name is not ("code" or "kbd" or "samp") || html.Tag.AsSpan().TrimEnd().EndsWith("/>")) continue;
                    if (tag.Groups[1].Length == 0) tags.Push((name, html.Span.Start));
                    else if (tags.TryPeek(out var open) && open.Tag == name)
                        Protect(new SourceSpan(tags.Pop().Start, html.Span.End));
                }
                if (tags.Count > 0) Protect(new SourceSpan(tags.Last().Start, end));
            }

            // An unfinished inline code span can extend across a soft line break during typing.
            for (var i = Math.Max(0, block.Span.Start); i <= end; i++)
            {
                if (text[i] != '`' || mask[i] || IsEscaped(text, i)) continue;
                Protect(new SourceSpan(i, end));
                break;
            }
        }

        return mask;
    }
}
