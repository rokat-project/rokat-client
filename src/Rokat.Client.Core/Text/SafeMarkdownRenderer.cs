using System.Buffers;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Core.Text;

public enum SafeMarkdownBlockKind
{
    Paragraph,
    Quote,
    ListItem,
    Code
}

public sealed record SafeMarkdownInline(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Code = false,
    Uri? Link = null);

public sealed record SafeMarkdownBlock(
    SafeMarkdownBlockKind Kind,
    ImmutableArray<SafeMarkdownInline> Inlines,
    int Depth = 0,
    string? Prefix = null);

public sealed record SafeMarkdownDocument(ImmutableArray<SafeMarkdownBlock> Blocks)
{
    public string PlainText => string.Join('\n',
        Blocks.Select(block =>
            (block.Prefix ?? string.Empty) + string.Concat(block.Inlines.Select(span => span.Text))));
}

/// <summary>Converts CommonMark AST to an inert allowlisted render model without HTML rendering or external resource loading.</summary>
public static class SafeMarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAutoLinks().UsePreciseSourceLocation().EnableTrackTrivia().Build();

    private static readonly Regex RokatLink = new("""\brokat://[^\s<>"'`]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly SearchValues<char> RichSyntax = SearchValues.Create("*_~`#>[]\r\n\t\\<&^=|+-!@\";{}");

    public static SafeMarkdownDocument Render(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return new SafeMarkdownDocument([]);
        var blocks = ImmutableArray.CreateBuilder<SafeMarkdownBlock>();
        foreach (var block in Markdown.Parse(markdown, Pipeline)) AppendBlock(block, markdown, blocks, 0, null, null);
        return new SafeMarkdownDocument(blocks.ToImmutable());
    }

    /// <summary>Detects document syntax, optionally including emoji that a lightweight native inline view can handle itself.</summary>
    public static bool RequiresRichRendering(string? markdown, bool includeEmoji = true)
    {
        if (string.IsNullOrEmpty(markdown)) return false;
        if (includeEmoji)
        {
            for (var index = 0; index < markdown.Length; index++)
            {
                var character = markdown[index];
                if (RichSyntax.Contains(character) || character is '\u00A9' or '\u00AE' or '\u3030' or '\u303D'
                    or '\u3297' or '\u3299' or >= '\u2000' and <= '\u2BFF' or '\uFE0F' || char.IsSurrogate(character))
                    return true;
                if (character == ':' && index + 1 < markdown.Length && !char.IsWhiteSpace(markdown[index + 1]))
                    return true;
            }
        }
        else
        {
            // A conservative gate keeps ordinary chat out of the document renderer.
            if (markdown.AsSpan().ContainsAny(RichSyntax)) return true;
            for (var index = markdown.IndexOf(':'); index >= 0 && index + 1 < markdown.Length;
                 index = markdown.IndexOf(':', index + 1))
                if (!char.IsWhiteSpace(markdown[index + 1])) return true;
        }

        if (markdown.Contains("www.", StringComparison.OrdinalIgnoreCase)) return true;

        var start = 0;
        while (start < markdown.Length && markdown[start] == ' ') start++;
        if (start >= 4) return true;
        var markerEnd = start;
        while (markerEnd < markdown.Length && char.IsAsciiLetterOrDigit(markdown[markerEnd])) markerEnd++;
        return markerEnd > start && markerEnd + 1 < markdown.Length &&
               markdown[markerEnd] is '.' or ')' && char.IsWhiteSpace(markdown[markerEnd + 1]);
    }

    public static string ToPlainText(string? markdown)
    {
        return Render(markdown).PlainText;
    }

    public static bool IsSafeLink(string? value, out Uri? link)
    {
        link = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is "http" or "https" && string.IsNullOrEmpty(parsed.UserInfo))
        {
            link = parsed;
            return true;
        }

        if (parsed.Scheme != "rokat") return false;
        if (ContentLinkParser.TryParse(value, out _))
        {
            link = parsed;
            return true;
        }

        try
        {
            _ = new ConnectionLinkParser().Parse(value);
            link = parsed;
            return true;
        }
        catch (ConnectionLinkParseException)
        {
            // Invalid rokat links are rendered as inert text and are not a renderer failure.
        }

        return false;
    }

    private static void AppendBlock(Block block, string source, ImmutableArray<SafeMarkdownBlock>.Builder output,
        int depth, SafeMarkdownBlockKind? overrideKind, string? prefix)
    {
        switch (block)
        {
            case ParagraphBlock paragraph:
                output.Add(new SafeMarkdownBlock(overrideKind ?? SafeMarkdownBlockKind.Paragraph,
                    ParseInline(paragraph.Inline, source), depth, prefix));
                break;
            case CodeBlock code:
                output.Add(new SafeMarkdownBlock(SafeMarkdownBlockKind.Code,
                    [new SafeMarkdownInline(code.Lines.ToString(), Code: true)], depth));
                break;
            case QuoteBlock quote:
                foreach (var child in quote)
                    AppendBlock(child, source, output, depth + 1, SafeMarkdownBlockKind.Quote, null);
                break;
            case ListBlock list:
                var ordinal = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var first = true;
                    foreach (var child in item)
                    {
                        AppendBlock(child, source, output, depth + 1, SafeMarkdownBlockKind.ListItem,
                            first ? list.IsOrdered ? $"{ordinal}. " : "• " : null);
                        first = false;
                    }

                    ordinal++;
                }

                break;
            default:
                // Headers, HTML and unsupported blocks remain source text instead of being discarded.
                output.Add(new SafeMarkdownBlock(SafeMarkdownBlockKind.Paragraph,
                    [new SafeMarkdownInline(Source(block, source))], depth));
                break;
        }
    }

    private static ImmutableArray<SafeMarkdownInline> ParseInline(ContainerInline? container, string source)
    {
        var spans = ImmutableArray.CreateBuilder<SafeMarkdownInline>();
        if (container is not null) AppendInline(container, source, spans, false, false, null);
        return spans.ToImmutable();
    }

    private static void AppendInline(Inline inline, string source, ImmutableArray<SafeMarkdownInline>.Builder output,
        bool bold, bool italic, Uri? link)
    {
        switch (inline)
        {
            case LiteralInline literal:
                AppendLiteral(literal.Content.ToString(), output, bold, italic, link);
                break;
            case CodeInline code:
                output.Add(new SafeMarkdownInline(code.Content, bold, italic, true));
                break;
            case LineBreakInline:
                output.Add(new SafeMarkdownInline("\n"));
                break;
            case EmphasisInline { DelimiterChar: '*' or '_' } emphasis:
                foreach (var child in emphasis)
                    AppendInline(child, source, output, bold || emphasis.DelimiterCount >= 2,
                        italic || emphasis.DelimiterCount == 1, link);
                break;
            case LinkInline { IsImage: false } hyperlink when IsSafeLink(hyperlink.Url, out var safeLink):
                foreach (var child in hyperlink) AppendInline(child, source, output, bold, italic, safeLink);
                break;
            case AutolinkInline { IsEmail: false } auto when IsSafeLink(auto.Url, out var safeAutoLink):
                output.Add(new SafeMarkdownInline(auto.Url, bold, italic, Link: safeAutoLink));
                break;
            case LinkInline:
            case HtmlInline:
            case AutolinkInline:
                output.Add(new SafeMarkdownInline(Source(inline, source), bold, italic));
                break;
            case ContainerInline children:
                foreach (var child in children) AppendInline(child, source, output, bold, italic, link);
                break;
            default:
                output.Add(new SafeMarkdownInline(Source(inline, source), bold, italic));
                break;
        }
    }

    private static void AppendLiteral(string text, ImmutableArray<SafeMarkdownInline>.Builder output,
        bool bold, bool italic, Uri? link)
    {
        if (link is not null)
        {
            output.Add(new SafeMarkdownInline(text, bold, italic, Link: link));
            return;
        }

        // Markdig handles web URLs; only the application's validated internal scheme
        // needs recognition in otherwise plain text. Code and HTML never reach this path.
        var offset = 0;
        foreach (Match match in RokatLink.Matches(text))
        {
            var value = TrimUnbalancedLinkSuffix(match.ValueSpan.TrimEnd(".,;:!?")).ToString();
            if (!IsSafeLink(value, out var safe)) continue;
            if (match.Index > offset) output.Add(new SafeMarkdownInline(text[offset..match.Index], bold, italic));
            output.Add(new SafeMarkdownInline(value, bold, italic, Link: safe));
            offset = match.Index + value.Length;
        }

        if (offset < text.Length) output.Add(new SafeMarkdownInline(text[offset..], bold, italic));
    }

    private static ReadOnlySpan<char> TrimUnbalancedLinkSuffix(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || value[^1] is not (')' or ']' or '}')) return value;
        var parentheses = 0;
        var brackets = 0;
        var braces = 0;
        foreach (var character in value)
        {
            switch (character)
            {
                case '(': parentheses--; break;
                case ')': parentheses++; break;
                case '[': brackets--; break;
                case ']': brackets++; break;
                case '{': braces--; break;
                case '}': braces++; break;
            }
        }

        // Preserve the order of the existing punctuation rules for mixed suffixes.
        value = TrimClosingDelimiter(value, ')', parentheses);
        value = TrimClosingDelimiter(value, ']', brackets);
        return TrimClosingDelimiter(value, '}', braces);
    }

    private static ReadOnlySpan<char> TrimClosingDelimiter(ReadOnlySpan<char> value, char delimiter, int excess)
    {
        while (excess > 0 && !value.IsEmpty && value[^1] == delimiter)
        {
            value = value[..^1];
            excess--;
        }

        return value;
    }

    private static string Source(MarkdownObject node, string source)
    {
        return node.Span.Start >= 0 && node.Span.End < source.Length
            ? source[node.Span.Start..(node.Span.End + 1)]
            : string.Empty;
    }
}
