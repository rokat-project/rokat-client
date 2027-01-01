using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig.Extensions.Footnotes;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Renders the supported HTML subset as native chat controls without executing embedded content.</summary>
internal sealed partial class RokatMarkdownRenderer
{
    private bool TryHtmlBlock(HtmlBlock html, out Control? result, out int consumedEnd)
    {
        consumedEnd = html.Span.End;
        result = null;
        if (html.Span.Start < 0 || html.Span.Start >= markdownSource.Length) return false;
        var available = markdownSource.Length - html.Span.Start;
        var length = Math.Clamp(html.Span.End - html.Span.Start + 1, 0, available);
        var raw = markdownSource.Substring(html.Span.Start, length);
        var tokens = HtmlTokens(raw, true);
        var first = tokens.FirstOrDefault();
        if (first.Name is null || first.IsClosing || !IsHtmlBlockTag(first.Name)) return false;
        var closing = MatchingHtmlClose(tokens, 0);
        // A div/details containing Markdown may span several Markdig blocks.
        // Other HTML blocks never scan the rest of the conversation message.
        if (closing < 0 && first.Name is "div" or "details")
        {
            raw = markdownSource[html.Span.Start..];
            tokens = HtmlTokens(raw, true);
            closing = MatchingHtmlClose(tokens, 0);
        }

        if (closing >= 0)
            consumedEnd = Math.Max(consumedEnd, html.Span.Start + tokens[closing].End - 1);
        length = Math.Clamp(consumedEnd - html.Span.Start + 1, 0, raw.Length);
        var source = Source[html.Span.Start..(html.Span.Start + length)];
        var lineStart = markdownSource.LastIndexOf('\n', html.Span.Start) + 1;
        var prefix = markdownSource[lineStart..html.Span.Start];
        // A block nested in a Markdown quotation still has global source offsets.
        // Strip only the quote prefix that Markdig already removed from its lines.
        if (prefix.Contains('>') && prefix.All(character => character is '>' or ' ' or '\t'))
            source = source.Replace("\n" + prefix, "\n");
        result = RenderHtmlFragment(source, 0);
        return true;
    }

    private Control RenderHtmlFragment(MarkdownSource html, int depth)
    {
        using var recursion = _budget.Enter();
        if (depth >= 48) return InlineText(HtmlInlines(html));
        var panel = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        var tokens = HtmlTokens(html.Text);
        var start = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (!IsHtmlBlockTag(token.Name) && token.Name != "!") continue;
            AppendHtmlMarkdown(panel, html[start..token.Start]);
            start = token.End;
            if (token.Name == "!" || token.IsClosing) continue;
            if (token.Name == "hr")
            {
                panel.Children.Add(new Border
                { Height = 1, Background = Brush("RokatBorderBrush"), Margin = new Thickness(0, 6) });
                continue;
            }

            var close = MatchingHtmlClose(tokens, index);
            var bodyEnd = close == index ? token.End : close >= 0 ? tokens[close].Start : html.Text.Length;
            var body = html[token.End..bodyEnd];
            start = close >= 0 ? tokens[close].End : html.Text.Length;
            index = close >= 0 ? close : tokens.Count;
            if (token.Name is "script" or "style") continue;

            var child = token.Name switch
            {
                "details" => RenderHtmlDetails(token, body, depth),
                "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" => RenderHtmlText(token.Name, body),
                _ => RenderHtmlFragment(body, depth + 1)
            };

            foreach (var (name, value) in HtmlAttributes(token.Attributes)) ApplyHtmlAttribute(child, name, value);
            panel.Children.Add(child);
        }

        if (start < html.Text.Length) AppendHtmlMarkdown(panel, html[start..]);
        return panel;
    }

    private Expander RenderHtmlDetails(HtmlToken token, MarkdownSource body, int depth)
    {
        var bodyTokens = HtmlTokens(body.Text);
        var summaryIndex = -1;
        var nesting = 0;
        for (var summary = 0; summary < bodyTokens.Count; summary++)
        {
            var candidate = bodyTokens[summary];
            if (candidate.Name == "details") nesting += candidate.IsClosing ? -1 : 1;
            if (!(nesting == 0 && candidate is { Name: "summary", IsClosing: false })) continue;

            summaryIndex = summary;
            break;
        }

        MarkdownTextBlock header;
        var summaryClose = summaryIndex >= 0 ? MatchingHtmlClose(bodyTokens, summaryIndex) : -1;
        if (summaryClose >= 0)
        {
            var summary = bodyTokens[summaryIndex];
            var end = bodyTokens[summaryClose];
            var summaryInlines = HtmlInlines(body[summary.End..end.Start]);
            header = InlineText(summaryInlines);
            body = body.Remove(summary.Start, end.End);
        }
        else
        {
            header = CreateTextBlock();
            header.Text = Strings.Get("MarkdownDetails");
        }

        var expander = new Expander
        {
            Header = header,
            Content = RenderHtmlFragment(body, depth + 1),
            IsExpanded = HtmlAttributes(token.Attributes).ContainsKey("open"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        header.FontWeight = FontWeight.SemiBold;
        expander.Classes.Add("markdownDetails");
        header.ActivatePlainText = () => expander.IsExpanded = !expander.IsExpanded;
        return expander;
    }

    private MarkdownTextBlock RenderHtmlText(string name, MarkdownSource body)
    {
        var inlines = HtmlInlines(body);
        var text = InlineText(inlines);
        if (name == "p") return text;

        var level = name[1] - '0';
        ScaleText(text, level switch { 1 => 1.7, 2 => 1.45, 3 => 1.25, 4 => 1.1, _ => 1 });
        text.FontWeight = FontWeight.SemiBold;
        text.Margin = new Thickness(0, level < 3 ? 5 : 2, 0, 1);
        var anchor = HeadingAnchor(PlainText(inlines));
        if (anchor.Length > 0) _anchors.TryAdd(anchor, text);
        return text;
    }

    private void AppendHtmlMarkdown(StackPanel panel, MarkdownSource fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment.Text)) return;
        var source = fragment.Text + _references?.Suffix;
        var renderer = new RokatMarkdownRenderer(markdownOwner, source, _anchors)
        { _references = _references, _budget = _budget, _fragment = fragment with { Text = source } };
        var document = fragment.Parse(suffix: _references?.Suffix);
        // Context definitions are fallback parser input. Render only the fragment's own content.
        foreach (var block in document.Where(block => block is not (LinkReferenceDefinitionGroup or FootnoteGroup) &&
                                                      block.Span.Start < fragment.Text.Length))
        {
            // A standalone inline or unknown HTML tag can form an HTML block in
            // CommonMark. Force inline parsing instead of recursively parsing it.
            if (block is HtmlBlock html)
            {
                var end = Math.Min(fragment.Text.Length, html.Span.End + 1);
                panel.Children.Add(renderer.InlineText(HtmlInlines(fragment[html.Span.Start..end])));
            }
            else
            {
                var rendered = renderer.RenderBlocks([block]);
                foreach (var child in rendered.Children.ToArray())
                {
                    rendered.Children.Remove(child);
                    panel.Children.Add(child);
                }
            }
        }
    }

    private ContainerInline? HtmlInlines(MarkdownSource html)
    {
        // The prefix prevents a leading HTML tag from becoming an HtmlBlock.
        var flattened = html.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
        var document = flattened.Parse("\u200B", _references?.Suffix);
        var inline = document.OfType<ParagraphBlock>().FirstOrDefault()?.Inline;
        if (inline?.FirstChild is not LiteralInline literal || !literal.Content.ToString().StartsWith('\u200B'))
            return inline;

        literal.Content.Start++;
        if (literal.Content.IsEmpty) literal.Remove();

        return inline;
    }

    private void ApplyHtmlAttribute(Control control, string name, string? value)
    {
        switch (name.ToLowerInvariant())
        {
            case "id" when !string.IsNullOrWhiteSpace(value):
                _anchors.TryAdd(value, control);
                break;
            case "title" when !string.IsNullOrEmpty(value):
                ToolTip.SetTip(control, value);
                break;
            case "dir":
                if (value?.Equals("rtl", StringComparison.OrdinalIgnoreCase) == true)
                    control.FlowDirection = FlowDirection.RightToLeft;
                else if (value?.Equals("ltr", StringComparison.OrdinalIgnoreCase) == true)
                    control.FlowDirection = FlowDirection.LeftToRight;
                break;
            case "align":
                var alignment = value?.ToLowerInvariant() switch
                {
                    "left" => TextAlignment.Left,
                    "center" => TextAlignment.Center,
                    "right" => TextAlignment.Right,
                    "justify" => TextAlignment.Justify,
                    _ => (TextAlignment?)null
                };
                if (alignment is null) break;
                foreach (var text in HtmlTextDescendants(control))
                    if (!text.IsSet(TextBlock.TextAlignmentProperty))
                        text.TextAlignment = alignment.Value;
                break;
        }
    }

    private static IEnumerable<TextBlock> HtmlTextDescendants(Control control)
    {
        if (control is TextBlock text) yield return text;
        var children = control switch
        {
            Panel panel => panel.Children,
            Decorator { Child: { } child } => [child],
            Expander expander => new[] { expander.Header as Control, expander.Content as Control }.OfType<Control>(),
            ContentControl { Content: Control content } => [content],
            _ => []
        };
        foreach (var child in children)
            foreach (var descendant in HtmlTextDescendants(child))
                yield return descendant;
    }

    private static bool IsHtmlBlockTag(string name)
    {
        return name is "details" or "div" or "p" or
            "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "hr" or "script" or "style";
    }

    private static int MatchingHtmlClose(IReadOnlyList<HtmlToken> tokens, int start)
    {
        if (tokens[start].SelfClosing) return start;
        var depth = 1;
        for (var index = start + 1; index < tokens.Count; index++)
        {
            if (tokens[index].Name != tokens[start].Name || tokens[index].SelfClosing) continue;
            depth += tokens[index].IsClosing ? -1 : 1;
            if (depth == 0) return index;
        }

        return -1;
    }

    private static List<HtmlToken> HtmlTokens(string html, bool stopAfterFirstElement = false)
    {
        var result = new List<HtmlToken>();
        var codeRanges = HtmlCodeRanges(html);
        var codeIndex = 0;
        var firstDepth = 0;
        for (var position = 0; position < html.Length && result.Count < 8192;)
        {
            var start = html.IndexOf('<', position);
            if (start < 0) break;
            while (codeIndex < codeRanges.Count && codeRanges[codeIndex].End <= start) codeIndex++;
            if (codeIndex < codeRanges.Count && codeRanges[codeIndex].Start <= start)
            {
                position = codeRanges[codeIndex].End;
                continue;
            }

            if (html.AsSpan(start).StartsWith("<!--", StringComparison.Ordinal))
            {
                var endComment = html.IndexOf("-->", start + 4, StringComparison.Ordinal);
                position = endComment < 0 ? html.Length : endComment + 3;
                result.Add(new HtmlToken(start, position, "!", false, true, string.Empty));
                continue;
            }

            var cursor = start + 1;
            var closing = cursor < html.Length && html[cursor] == '/';
            if (closing) cursor++;
            var nameStart = cursor;
            while (cursor < html.Length && char.IsAsciiLetterOrDigit(html[cursor])) cursor++;
            if (nameStart == cursor)
            {
                position = cursor;
                continue;
            }

            var name = html[nameStart..cursor].ToLowerInvariant();
            var attributesStart = cursor;
            var quote = '\0';
            for (; cursor < html.Length; cursor++)
            {
                var character = html[cursor];
                if (quote != '\0')
                {
                    if (character == quote) quote = '\0';
                }
                else if (character is '\'' or '"')
                {
                    quote = character;
                }
                else if (character == '>')
                {
                    break;
                }
            }

            if (cursor >= html.Length) break;
            var raw = html[attributesStart..cursor];
            var token = new HtmlToken(start, cursor + 1, name, closing,
                raw.TrimEnd().EndsWith('/') || name is "hr" or "br" or "img", raw);
            result.Add(token);
            position = cursor + 1;
            if (!(stopAfterFirstElement && name == result[0].Name)) continue;

            if (!token.SelfClosing) firstDepth += closing ? -1 : 1;
            if (firstDepth <= 0) break;
        }

        return result;
    }

    private static List<(int Start, int End)> HtmlCodeRanges(string html)
    {
        var fences = new List<(int Start, int End)>();
        var fenceStart = -1;
        var fenceCharacter = '\0';
        var fenceLength = 0;
        for (var start = 0; start < html.Length;)
        {
            var end = html.IndexOf('\n', start);
            if (end < 0) end = html.Length;
            var cursor = start;
            // Source spans inside quotations retain their quote markers.
            while (cursor < end && html[cursor] is ' ' or '\t' or '>') cursor++;
            if (cursor < end && html[cursor] is '`' or '~')
            {
                var character = html[cursor];
                var runStart = cursor;
                while (cursor < end && html[cursor] == character) cursor++;
                var count = cursor - runStart;
                switch (fenceStart)
                {
                    case < 0 when count >= 3:
                        {
                            fenceStart = start;
                            fenceCharacter = character;
                            fenceLength = count;
                        }
                        break;
                    case >= 0 when character == fenceCharacter && count >= fenceLength && html.AsSpan(cursor, end - cursor).Trim().IsEmpty:
                        {
                            fences.Add((fenceStart, end < html.Length ? end + 1 : end));
                            fenceStart = -1;
                        }
                        break;
                }
            }

            start = end + 1;
        }

        if (fenceStart >= 0) fences.Add((fenceStart, html.Length));

        var runs = new List<(int Start, int End)>();
        var runSections = new List<int>();
        var fenceIndex = 0;
        for (var position = 0; position < html.Length;)
        {
            while (fenceIndex < fences.Count && fences[fenceIndex].End <= position) fenceIndex++;
            if (fenceIndex < fences.Count && fences[fenceIndex].Start <= position)
            {
                position = fences[fenceIndex].End;
                continue;
            }

            if (html[position] != '`')
            {
                position++;
                continue;
            }

            var start = position++;
            while (position < html.Length && html[position] == '`') position++;
            runs.Add((start, position));
            runSections.Add(fenceIndex);
        }

        // Matching runs are indexed once, avoiding rescans for unmatched backticks.
        var following = new int[runs.Count];
        var lastRun = new Dictionary<int, int>();
        for (var index = runs.Count - 1; index >= 0; index--)
        {
            if (index + 1 < runs.Count && runSections[index] != runSections[index + 1]) lastRun.Clear();
            var count = runs[index].End - runs[index].Start;
            following[index] = lastRun.GetValueOrDefault(count, -1);
            lastRun[count] = index;
        }

        var ranges = new List<(int Start, int End)>(fences);
        for (var index = 0; index < runs.Count;)
        {
            var next = following[index];
            if (next < 0)
            {
                index++;
                continue;
            }

            ranges.Add((runs[index].Start, runs[next].End));
            index = next + 1;
        }

        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        return ranges;
    }

    private static Dictionary<string, string?> HtmlAttributes(string source)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var cursor = 0; cursor < source.Length;)
        {
            while (cursor < source.Length && (char.IsWhiteSpace(source[cursor]) || source[cursor] == '/')) cursor++;
            var start = cursor;
            while (cursor < source.Length &&
                   (char.IsAsciiLetterOrDigit(source[cursor]) || source[cursor] is '-' or '_' or ':')) cursor++;
            if (cursor == start)
            {
                cursor++;
                continue;
            }

            var name = source[start..cursor];
            while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
            string? value = null;
            if (cursor < source.Length && source[cursor] == '=')
            {
                cursor++;
                while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
                var quote = cursor < source.Length && source[cursor] is '\'' or '"' ? source[cursor++] : '\0';
                start = cursor;
                while (cursor < source.Length &&
                       (quote != '\0' ? source[cursor] != quote : !char.IsWhiteSpace(source[cursor]))) cursor++;
                value = WebUtility.HtmlDecode(source[start..cursor]);
                if (quote != '\0' && cursor < source.Length) cursor++;
            }

            result.TryAdd(name, value);
        }

        return result;
    }

    private readonly record struct HtmlToken(
        int Start,
        int End,
        string Name,
        bool IsClosing,
        bool SelfClosing,
        string Attributes);
}
