using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Keeps a server emoji reference in one literal node before Markdown's shortcode and link parsers run.</summary>
internal sealed class ServerEmojiInlineParser : InlineParser
{
    public ServerEmojiInlineParser()
    {
        OpeningCharacters = [':'];
    }

    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        var start = slice.Start;
        const int length = RokatEmojiText.ServerEmojiLength;
        if (slice.Length < length || !RokatEmojiText.IsServerEmoji(slice.Text.AsSpan(start, length))) return false;
        var position = processor.GetSourcePosition(start, out var line, out var column);
        processor.Inline = new LiteralInline(new StringSlice(slice.Text, start, start + length - 1))
        {
            Span = new SourceSpan(position, processor.GetSourcePosition(start + length - 1, out _, out _)),
            Line = line,
            Column = column
        };
        slice.Start += length;
        return true;
    }
}
