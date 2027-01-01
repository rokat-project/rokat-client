using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Keeps a confirmed name intact even when it contains Markdown delimiters.</summary>
internal sealed class ProfileMentionInlineParser : InlineParser
{
    public ProfileMentionInlineParser() => OpeningCharacters = ['@'];

    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        if (processor.Context is not MentionContext context) return false;
        var start = processor.GetSourcePosition(slice.Start, out var line, out var column);
        if (!context.Ranges.TryGetValue(start - context.PrefixLength, out var mention) ||
            !slice.AsSpan().StartsWith(mention.Text, StringComparison.Ordinal)) return false;
        var end = slice.Start + mention.Text.Length - 1;
        processor.Inline = new ProfileMentionInline(mention)
        {
            Span = new SourceSpan(start, processor.GetSourcePosition(end, out _, out _)),
            Line = line,
            Column = column
        };
        slice.Start = end + 1;
        return true;
    }
}

/// <summary>Keeps the mention separate from literal nodes that Markdig merges with adjacent text.</summary>
internal sealed class ProfileMentionInline(ProfileMention mention) : LeafInline
{
    public ProfileMention Mention { get; } = mention;
}

/// <summary>Scopes mention positions to one parse without changing the shared Markdown pipeline.</summary>
internal sealed class MentionContext(IReadOnlyDictionary<int, ProfileMention> ranges, int prefixLength)
    : MarkdownParserContext
{
    public IReadOnlyDictionary<int, ProfileMention> Ranges { get; } = ranges;
    public int PrefixLength { get; } = prefixLength;
}
