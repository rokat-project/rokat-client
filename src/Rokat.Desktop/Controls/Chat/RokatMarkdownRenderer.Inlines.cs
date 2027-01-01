using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Markdig.Extensions.Abbreviations;
using Markdig.Extensions.Emoji;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.TaskLists;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Creates selectable native inline content from Markdig nodes without converting messages to HTML.</summary>
internal sealed partial class RokatMarkdownRenderer
{
    private static readonly FuncValueConverter<double, double> SmallInlineSize = new(size => size * .8);
    private static readonly FontFamily CodeFont = new("Consolas, Menlo, monospace");

    [GeneratedRegex("""rokat://(?:connect|content)\?[^\s<>"'`]+""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionLinkRegex();

    [GeneratedRegex("""^<\s*(/?)\s*([A-Za-z][A-Za-z0-9]*)\b((?:"[^"]*"|'[^']*'|[^'">])*)>\s*$""",
        RegexOptions.CultureInvariant)]
    internal static partial Regex InlineTagRegex();

    [GeneratedRegex("([A-Za-z_:][A-Za-z0-9_:.-]*)\\s*(?:=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'=<>`]+)))?",
        RegexOptions.CultureInvariant)]
    private static partial Regex InlineAttributeRegex();

    private MarkdownTextBlock InlineText(ContainerInline? container)
    {
        var text = CreateTextBlock();
        WriteInlines(text.Inlines!, container);
        // A fixed text line height clips native image controls, including their load button.
        // Let the formatter include their measured height and keep ordinary paragraphs at the chat rhythm.
        if (ContainsControl(text.Inlines!)) text.ClearValue(TextBlock.LineHeightProperty);
        PropagateBaselines(text.Inlines!, BaselineAlignment.Baseline);
        foreach (var anchor in text.AnchorNames) _anchors.TryAdd(anchor, text);
        return text;
    }

    private bool ContainsControl(InlineCollection inlines)
    {
        using var depth = _budget.Enter();
        foreach (var inline in inlines)
        {
            _budget.Consume();
            if (inline is InlineUIContainer || (inline is Span span && ContainsControl(span.Inlines))) return true;
        }

        return false;
    }

    private void PropagateBaselines(InlineCollection inlines, BaselineAlignment inherited)
    {
        using var depth = _budget.Enter();
        // Unlike font size and decorations, Avalonia's baseline alignment is not inherited.
        // Assign it to the leaf runs that create TextRunProperties, respecting nested overrides.
        foreach (var inline in inlines)
        {
            _budget.Consume();
            if (inline is Span span)
                PropagateBaselines(span.Inlines,
                    span.BaselineAlignment == BaselineAlignment.Baseline ? inherited : span.BaselineAlignment);
            else if (inline.BaselineAlignment == BaselineAlignment.Baseline && inherited != BaselineAlignment.Baseline)
                inline.BaselineAlignment = inherited;
        }
    }

    private void WriteInlines(InlineCollection target, ContainerInline? container, bool allowMentions = true)
    {
        if (container is null) return;
        using var depth = _budget.Enter();
        var html = new Stack<(string Name, InlineCollection Parent)>();
        var current = target;
        string? suppressed = null;
        foreach (var node in container)
        {
            _budget.Consume();
            if (node is HtmlInline markup)
            {
                var tag = InlineTagRegex().Match(markup.Tag);
                if (suppressed is not null)
                {
                    if (tag.Success && tag.Groups[1].Length != 0 &&
                        tag.Groups[2].Value.Equals(suppressed, StringComparison.OrdinalIgnoreCase))
                        suppressed = null;
                    continue;
                }

                if (tag.Success && tag.Groups[1].Length == 0 &&
                    tag.Groups[2].Value.ToLowerInvariant() is "script" or "style")
                {
                    suppressed = tag.Groups[2].Value;
                    continue;
                }

                WriteInlineHtml(ref current, html, markup.Tag);
                continue;
            }

            if (suppressed is not null) continue;
            WriteInline(current, node, allowMentions &&
                !html.Any(wrapper => wrapper.Name is "a" or "code" or "kbd" or "samp"));
        }
    }

    private void WriteInline(InlineCollection target, Markdig.Syntax.Inlines.Inline node, bool allowMentions)
    {
        if (node.TryGetAttributes() is not null &&
            node is not EmphasisInline and not LinkInline { IsImage: false })
        {
            var attributes = new MarkdownHintSpan();
            ApplyInlineAttributes(attributes, node);
            target.Add(attributes);
            target = attributes.Inlines;
        }

        switch (node)
        {
            case EmojiInline emoji:
                WriteEmoji(target, emoji.Content.ToString());
                break;
            case ProfileMentionInline profile:
                if (allowMentions) WriteProfileMention(target, profile.Mention);
                else WriteEmoji(target, profile.Mention.Text);
                break;
            case LiteralInline literal:
                WriteContentLinks(target, literal.Content.ToString());
                break;
            case HtmlEntityInline entity:
                WriteEmoji(target, entity.Transcoded.ToString());
                break;
            case LineBreakInline:
                target.Add(new LineBreak());
                break;
            case CodeInline code:
                var codeSpan = CodeSpan();
                codeSpan.Inlines.Add(new Run(code.Content));
                target.Add(codeSpan);
                break;
            case EmphasisInline emphasis:
                var span = Emphasis(emphasis);
                WriteInlines(span.Inlines, emphasis, allowMentions);
                ApplyInlineAttributes(span, node);
                target.Add(span);
                break;
            case LinkInline { IsImage: true } link:
                target.Add(
                    new InlineUIContainer(Image(link.GetDynamicUrl?.Invoke() ?? link.Url ?? "", PlainText(link))));
                break;
            case LinkInline link:
                var url = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
                var hyperlink = Link(url, link.Title);
                if (hyperlink is null)
                {
                    WriteInlines(target, link, allowMentions: false);
                }
                else
                {
                    var contentLabel = RokatContentLinks.Label(url);
                    if (contentLabel is not null && PlainText(link).Equals(url, StringComparison.OrdinalIgnoreCase))
                        WriteEmoji(hyperlink.Inlines, contentLabel);
                    else WriteInlines(hyperlink.Inlines, link, allowMentions: false);
                    ApplyInlineAttributes(hyperlink, node);
                    target.Add(hyperlink);
                }

                break;
            case AutolinkInline automatic:
                var auto = !automatic.IsEmail ? Link(automatic.Url, automatic.Url) : null;
                if (auto is null)
                {
                    target.Add(new Run(automatic.Url));
                }
                else
                {
                    WriteEmoji(auto.Inlines, RokatContentLinks.Label(automatic.Url) ?? automatic.Url);
                    target.Add(auto);
                }

                break;
            case FootnoteLink footnote:
                // Definitions receive backlinks from the render-local reference registry,
                // including references parsed inside native HTML wrappers.
                if (footnote.IsBackLink) break;
                var (number, index) = FootnoteIdentity(footnote);
                var label = footnote.Footnote.Label;
                var reference = "fnref:" + label + ":" + index;
                var note = Link("#fn:" + label, "[" + number + "]", reference)!;
                note.BaselineAlignment = BaselineAlignment.Superscript;
                ScaleInline(note);
                note.Inlines.Add(new Run(number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                target.Add(note);
                break;
            case AbbreviationInline abbreviation:
                var hint = new MarkdownHintSpan { Title = abbreviation.Abbreviation.Text.ToString() };
                hint.Inlines.Add(new Run(abbreviation.Abbreviation.Label));
                target.Add(hint);
                break;
            case TaskList task:
                target.Add(new Run(task.Checked ? "☑ " : "☐ ")
                { Foreground = Brush(task.Checked ? "RokatSuccessBrush" : "RokatMutedBrush") });
                break;
            case ContainerInline nested:
                WriteInlines(target, nested, allowMentions);
                break;
            default:
                var source = InlineSource(node);
                if (source.Length > 0) WriteEmoji(target, source);
                break;
        }
    }

    private MarkdownHintSpan Emphasis(EmphasisInline emphasis)
    {
        var span = new MarkdownHintSpan();
        switch (emphasis.DelimiterChar)
        {
            case '*' or '_':
                if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeight.Bold;
                if (emphasis.DelimiterCount % 2 == 1) span.FontStyle = FontStyle.Italic;
                break;
            case '~' when emphasis.DelimiterCount >= 2: span.TextDecorations = TextDecorations.Strikethrough; break;
            case '~':
                span.BaselineAlignment = BaselineAlignment.Subscript;
                ScaleInline(span);
                break;
            case '^':
                span.BaselineAlignment = BaselineAlignment.Superscript;
                ScaleInline(span);
                break;
            case '+': span.TextDecorations = TextDecorations.Underline; break;
            case '=': span.Background = Brush("RokatSelectedBrush"); break;
            case '"': span.FontStyle = FontStyle.Italic; break;
        }

        return span;
    }

    private MarkdownHintSpan CodeSpan()
    {
        return new MarkdownHintSpan
        {
            FontFamily = CodeFont,
            Background = Brush("RokatInsetBrush")
        };
    }

    private void ScaleInline(Span span)
    {
        span.Bind(TextElement.FontSizeProperty,
            CompiledBinding.Create((SafeMarkdownView owner) => owner.FontSize,
                source: markdownOwner, converter: SmallInlineSize));
    }

    private MarkdownLinkSpan? Link(string target, string? title = null, string? anchor = null)
    {
        if (!target.StartsWith('#') && !SafeMarkdownRenderer.IsSafeLink(target, out _)) return null;
        return new MarkdownLinkSpan
        {
            Target = target,
            Title = string.IsNullOrEmpty(title) ? target : title,
            Anchor = anchor,
            Foreground = Brush(ContentLinkParser.TryParse(target, out _)
                ? "RokatContentLinkBrush"
                : "RokatAccentTextBrush"),
            TextDecorations = TextDecorations.Underline
        };
    }

    private void WriteProfileMention(InlineCollection target, Models.Chat.ProfileMention mention)
    {
        var span = new MarkdownProfileSpan
        {
            Mention = mention,
            Foreground = Brush("RokatAccentTextBrush"),
            FontWeight = FontWeight.SemiBold
        };
        WriteEmoji(span.Inlines, mention.Text);
        target.Add(span);
    }

    private void WritePlainText(InlineCollection target, string value, int sourceOffset)
    {
        var cursor = 0;
        if (sourceOffset >= 0 && value.Contains('@') && markdownOwner.ProfileMentions is { Count: > 0 } mentions)
        {
            foreach (var mention in mentions)
            {
                var start = mention.Offset - sourceOffset;
                if (start >= value.Length) break;
                if (start < cursor || !value.AsSpan(start).StartsWith(mention.Text, StringComparison.Ordinal)) continue;
                if (start > cursor) WriteContentLinks(target, value[cursor..start]);
                WriteProfileMention(target, mention);
                cursor = start + mention.Text.Length;
            }
        }
        if (cursor < value.Length) WriteContentLinks(target, value[cursor..]);
    }

    private void WriteContentLinks(InlineCollection target, string value)
    {
        if (markdownOwner.IsPlainLabel || !value.Contains("rokat://", StringComparison.OrdinalIgnoreCase) ||
            (!markdownOwner.UseMarkdown && !markdownSource.Contains("rokat://content?", StringComparison.OrdinalIgnoreCase)))
        {
            WriteEmoji(target, value);
            return;
        }

        var start = 0;
        foreach (Match match in ConnectionLinkRegex().Matches(value))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', ':', '!');
            foreach (var (open, close) in new[] { ('(', ')'), ('[', ']'), ('{', '}') })
                while (candidate.EndsWith(close) && candidate.Count(character => character == close) >
                       candidate.Count(character => character == open))
                    candidate = candidate[..^1];
            var link = Link(candidate);
            if (link is null) continue;
            WriteEmoji(target, value[start..match.Index]);
            WriteEmoji(link.Inlines, RokatContentLinks.Label(candidate) ?? candidate);
            target.Add(link);
            start = match.Index + candidate.Length;
        }

        WriteEmoji(target, value[start..]);
    }

    private void WriteEmoji(InlineCollection target, string value)
    {
        RokatEmojiText.Write(markdownOwner, value, target.Add);
    }

    private static void ApplyInlineAttributes(Span span, MarkdownObject node)
    {
        if (node.TryGetAttributes() is not { } attributes) return;
        if (span is not MarkdownHintSpan hint) return;
        hint.Anchor ??= attributes.Id;
        foreach (var (key, value) in attributes.Properties ?? [])
            if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
                hint.Title = value;
    }

    private void WriteInlineHtml(ref InlineCollection current, Stack<(string Name, InlineCollection Parent)> wrappers,
        string markup)
    {
        if (markup.StartsWith("<!--", StringComparison.Ordinal) &&
            markup.EndsWith("-->", StringComparison.Ordinal)) return;
        var match = InlineTagRegex().Match(markup);
        if (!match.Success)
        {
            WriteEmoji(current, markup);
            return;
        }

        var name = match.Groups[2].Value.ToLowerInvariant();
        if (match.Groups[1].Length != 0)
        {
            if (wrappers.All(wrapper => wrapper.Name != name)) return;

            while (wrappers.TryPop(out var wrapper))
            {
                current = wrapper.Parent;
                if (wrapper.Name == name) break;
            }

            return;
        }

        switch (name)
        {
            case "br":
                current.Add(new LineBreak());
                return;
            case "wbr":
                current.Add(new Run("\u200B"));
                return;
        }

        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attribute in InlineAttributeRegex().Matches(match.Groups[3].Value))
            attributes[attribute.Groups[1].Value] = WebUtility.HtmlDecode(
                attribute.Groups[2].Success ? attribute.Groups[2].Value :
                attribute.Groups[3].Success ? attribute.Groups[3].Value : attribute.Groups[4].Value);
        if (name == "img")
        {
            attributes.TryGetValue("src", out var image);
            attributes.TryGetValue("alt", out var alternative);
            var card = Image(image ?? "", alternative ?? "");
            if (attributes.TryGetValue("title", out var title)) ToolTip.SetTip(card, title);
            if (ImageDimension(attributes.GetValueOrDefault("width")) is { } width)
                card.MaxWidth = Math.Min(640, width);
            if (ImageDimension(attributes.GetValueOrDefault("height")) is { } height)
                card.MaxHeight = Math.Min(400, height) + 40;
            current.Add(new InlineUIContainer(card));
            return;
        }

        var span = name switch
        {
            "strong" or "b" => new Bold(),
            "em" or "i" or "cite" => new Italic(),
            "u" or "ins" => new Span { TextDecorations = TextDecorations.Underline },
            "s" or "strike" or "del" => new Span { TextDecorations = TextDecorations.Strikethrough },
            "mark" => new Span { Background = Brush("RokatSelectedBrush") },
            "sub" => new Span { BaselineAlignment = BaselineAlignment.Subscript },
            "sup" => new Span { BaselineAlignment = BaselineAlignment.Superscript },
            "small" => new Span(),
            "code" or "kbd" or "samp" => CodeSpan(),
            "a" when attributes.TryGetValue("href", out var address) => Link(address,
                attributes.GetValueOrDefault("title"),
                attributes.GetValueOrDefault("id") ?? attributes.GetValueOrDefault("name")) ?? new MarkdownHintSpan(),
            "a" or "span" => new MarkdownHintSpan
            {
                Title = attributes.GetValueOrDefault("title"),
                Anchor = attributes.GetValueOrDefault("id") ?? attributes.GetValueOrDefault("name")
            },
            _ => null
        };
        if (span is null) return;
        if (name is "sub" or "sup" or "small") ScaleInline(span);
        current.Add(span);
        if (markup.AsSpan().TrimEnd().EndsWith("/>")) return;

        wrappers.Push((name, current));
        current = span.Inlines;
    }

    private static double? ImageDimension(string? value)
    {
        if (value is null) return null;
        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) value = value[..^2];
        return int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var size) && size > 0
            ? size
            : null;
    }

    private string PlainText(ContainerInline? container)
    {
        var output = new StringBuilder();
        Append(container);
        return output.ToString();

        void Append(ContainerInline? children)
        {
            if (children is null) return;
            using var depth = _budget.Enter();
            foreach (var child in children)
            {
                _budget.Consume();
                switch (child)
                {
                    case ProfileMentionInline profile: output.Append(profile.Mention.Text); break;
                    case LiteralInline literal: output.Append(literal.Content); break;
                    case CodeInline code: output.Append(code.Content); break;
                    case HtmlEntityInline entity: output.Append(entity.Transcoded); break;
                    case LineBreakInline: output.Append('\n'); break;
                    case AbbreviationInline abbreviation: output.Append(abbreviation.Abbreviation.Label); break;
                    case AutolinkInline automatic: output.Append(automatic.Url); break;
                    case ContainerInline nested: Append(nested); break;
                }
            }
        }
    }

    private string InlineSource(MarkdownObject node)
    {
        return node.Span.Start >= 0 && node.Span.End < markdownSource.Length
            ? markdownSource[node.Span.Start..(node.Span.End + 1)]
            : string.Empty;
    }
}
