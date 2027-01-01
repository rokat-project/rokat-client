using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Tracks original mention identities through the slices and line normalization of native HTML blocks.</summary>
internal readonly record struct MarkdownSource(string Text, IReadOnlyDictionary<int, ProfileMention>? Ranges = null)
{
    public static MarkdownSource From(SafeMarkdownView owner, string text)
    {
        if (owner.ProfileMentions is not { Count: > 0 } mentions) return new(text);
        Dictionary<int, ProfileMention>? ranges = null;
        foreach (var mention in mentions)
        {
            var start = mention.Offset - owner.ProfileMentionOffset;
            if (start < 0 || start >= text.Length || !text.AsSpan(start).StartsWith(mention.Text, StringComparison.Ordinal))
                continue;
            (ranges ??= [])[start] = mention;
        }

        return new(text, ranges);
    }

    public MarkdownDocument Parse(string prefix = "", string? suffix = null)
    {
        var source = prefix + Text + suffix;
        var ranges = Ranges;
        if (ranges is null) return Markdown.Parse(source, SafeMarkdownView.ChatPipeline);

        // A display name can itself include a link delimiter. Preserve any existing link or code range.
        if (ranges.Values.Any(mention => mention.Text.AsSpan().ContainsAny("[]`<")))
        {
            var document = Markdown.Parse(source, SafeMarkdownView.ChatPipeline);
            var protectedSpans = document.Descendants().Where(node => node is LinkInline or CodeInline or HtmlInline)
                .Select(node => node.Span).ToArray();
            if (protectedSpans.Length != 0)
            {
                ranges = ranges.Where(pair => !protectedSpans.Any(span =>
                    pair.Key + prefix.Length <= span.End &&
                    pair.Key + prefix.Length + pair.Value.Text.Length > span.Start)).ToDictionary();
                if (ranges.Count == 0) return document;
            }
        }

        return Markdown.Parse(source, SafeMarkdownView.ChatPipeline, new MentionContext(ranges, prefix.Length));
    }

    public MarkdownSource this[Range range]
    {
        get
        {
            var (start, length) = range.GetOffsetAndLength(Text.Length);
            var text = Text[range];
            return Ranges is null ? new(text) : new(text, Map(offset => offset - start, length));
        }
    }

    public MarkdownSource Remove(int start, int end)
    {
        var text = Text.Remove(start, end - start);
        return Ranges is null ? new(text) : new(text, Map(offset =>
            offset < start ? offset : offset < end ? -1 : offset - (end - start), text.Length));
    }

    public MarkdownSource Replace(string oldValue, string newValue)
    {
        var source = Text;
        var text = source.Replace(oldValue, newValue, StringComparison.Ordinal);
        if (Ranges is null || oldValue.Length == newValue.Length || ReferenceEquals(source, text))
            return new(text, Ranges);
        return new(text, Map(offset => offset + source.AsSpan(0, offset).Count(oldValue.AsSpan()) *
            (newValue.Length - oldValue.Length), text.Length));
    }

    private Dictionary<int, ProfileMention>? Map(Func<int, int> rebase, int length)
    {
        Dictionary<int, ProfileMention>? result = null;
        foreach (var (offset, mention) in Ranges!)
        {
            var position = rebase(offset);
            if (position >= 0 && position <= length - mention.Text.Length) (result ??= [])[position] = mention;
        }

        return result;
    }
}
