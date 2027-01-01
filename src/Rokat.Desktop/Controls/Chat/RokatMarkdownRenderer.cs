using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Lucide.Avalonia;
using Markdig.Extensions.Abbreviations;
using Markdig.Extensions.Alerts;
using Markdig.Extensions.CustomContainers;
using Markdig.Extensions.DefinitionLists;
using Markdig.Extensions.Figures;
using Markdig.Extensions.Footers;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Converts the supported Markdig document tree directly to selectable, themed Avalonia controls.</summary>
internal sealed partial class RokatMarkdownRenderer(
    SafeMarkdownView markdownOwner,
    string markdownSource,
    Dictionary<string, Control>? anchors = null)
{
    private DocumentReferences? _references;
    private RenderBudget _budget = new();
    private MarkdownSource? _fragment;
    private MarkdownSource Source => _fragment ??= MarkdownSource.From(markdownOwner, markdownSource);
    private readonly Dictionary<string, Control> _anchors = anchors ?? new Dictionary<string, Control>(StringComparer.OrdinalIgnoreCase);

    public Control Render(MarkdownDocument document)
    {
        try
        {
            _references ??= CaptureReferences(document);
            var panel = RenderBlocks(document);
            if (_references.RenderedNotes.Count > 0) panel.Children.Add(RenderFootnotes());
            return panel;
        }
        catch (MarkdownRenderLimitException)
        {
            _anchors.Clear();
            var text = CreateTextBlock();
            text.Text = markdownSource.Trim();
            return text;
        }
    }

    internal Control RenderPlainText()
    {
        var text = CreateTextBlock();
        var label = markdownOwner.IsPlainLabel;
        WritePlainText(text.Inlines!, label ? markdownSource : markdownSource.Trim(),
            markdownOwner.ProfileMentionOffset + (label ? 0 : markdownSource.Length - markdownSource.TrimStart().Length));
        return text;
    }

    private StackPanel RenderBlocks(IEnumerable<Block> blocks)
    {
        using var depth = _budget.Enter();
        var panel = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        var items = blocks as IList<Block> ?? (Block[])[.. blocks];
        for (var index = 0; index < items.Count; index++)
        {
            _budget.Consume();
            var block = items[index];
            if (block is HtmlBlock html && TryHtmlBlock(html, out var child, out var consumedEnd))
                // Standard HTML parsing may split a div/details at blank lines. Its native
                // wrapper owns every Markdown block up to the matching closing tag.
                while (index + 1 < items.Count &&
                       items[index + 1] is not LinkReferenceDefinitionGroup and not FootnoteGroup &&
                       items[index + 1].Span.Start >= html.Span.Start && items[index + 1].Span.Start <= consumedEnd)
                {
                    var consumed = items[++index];
                    // An HtmlBlock can include ordinary text on the line after the
                    // closing tag. Keep that tail outside the native wrapper.
                    if (!(consumed.Span.End > consumedEnd && consumed.Span.End < markdownSource.Length)) continue;

                    if (child is StackPanel rendered)
                        AppendHtmlMarkdown(rendered, Source[(consumedEnd + 1)..(consumed.Span.End + 1)]);
                }
            else child = RenderBlock(block);

            if (child is null) continue;
            ApplyAttributes(block, child);
            panel.Children.Add(child);
        }

        return panel;
    }

    private Control? RenderBlock(Block block)
    {
        switch (block)
        {
            case YamlFrontMatterBlock or LinkReferenceDefinitionGroup:
                return null;
            case Table table:
                return RenderTable(table);
            case AlertBlock alert:
                return RenderAlert(alert);
            case HeadingBlock heading:
                var title = InlineText(heading.Inline);
                ScaleText(title, heading.Level switch { 1 => 1.7, 2 => 1.45, 3 => 1.25, 4 => 1.1, _ => 1 });
                title.FontWeight = FontWeight.SemiBold;
                title.Margin = new Thickness(0, heading.Level < 3 ? 5 : 2, 0, 1);
                var attributes = heading.TryGetAttributes();
                var anchor = attributes?.Id ?? HeadingAnchor(PlainText(heading.Inline));
                if (anchor.Length > 0) _anchors.TryAdd(anchor, title);
                return title;
            case CodeBlock code:
                var language = code is FencedCodeBlock fenced ? fenced.Info : null;
                return new MarkdownCodeBlock(markdownOwner, code.Lines.ToString(), language);
            case ListBlock list:
                return RenderList(list);
            case QuoteBlock quote:
                return Frame(RenderBlocks(quote), "RokatBorderBrush", false);
            case ThematicBreakBlock:
                return new Border { Height = 1, Background = Brush("RokatBorderBrush"), Margin = new Thickness(0, 6) };
            case FootnoteGroup:
                return null;
            case DefinitionTerm term:
                var termText = InlineText(term.Inline);
                termText.FontWeight = FontWeight.SemiBold;
                return termText;
            case DefinitionItem definition:
                var value = RenderBlocks(definition);
                value.Margin = new Thickness(16, 0, 0, 0);
                return value;
            case Figure figure:
                return new Border
                {
                    BorderBrush = Brush("RokatBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8),
                    Child = RenderBlocks(figure)
                };
            case FigureCaption caption:
                var captionText = InlineText(caption.Inline);
                captionText.FontStyle = FontStyle.Italic;
                captionText.Foreground = Brush("RokatMutedBrush");
                captionText.TextAlignment = TextAlignment.Center;
                return captionText;
            case FooterBlock footer:
                var footerPanel = RenderBlocks(footer);
                footerPanel.Opacity = 0.8;
                return footerPanel;
            case CustomContainer container:
                if (string.Equals(container.Info, "note", StringComparison.OrdinalIgnoreCase))
                {
                    var noteHeader = string.IsNullOrWhiteSpace(container.Arguments)
                        ? CreateTextBlock()
                        : InlineText(HtmlInlines(new MarkdownSource(container.Arguments.Trim())));
                    if (string.IsNullOrWhiteSpace(container.Arguments)) LocalizeHeader(noteHeader, "MarkdownAlertNote");
                    return RenderCallout(RenderBlocks(container), noteHeader, "RokatAccentTextBrush",
                        LucideIconKind.Info);
                }

                var contents = RenderBlocks(container);
                if (string.IsNullOrWhiteSpace(container.Arguments)) return Frame(contents, "RokatBorderBrush", true);

                var header = CreateTextBlock();
                header.Text = container.Arguments.Trim();
                header.FontWeight = FontWeight.SemiBold;
                contents.Children.Insert(0, header);
                return Frame(contents, "RokatBorderBrush", true);
            case HtmlBlock html:
                return RenderHtmlFragment(new MarkdownSource(html.Lines.ToString()), 0);
            case LeafBlock leaf:
                return InlineText(leaf.Inline);
            case ContainerBlock container:
                return RenderBlocks(container);
            default:
                return null;
        }
    }

    private StackPanel RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = list.IsLoose ? 5 : 2 };
        var number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            ? start
            : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
            var task = item.FirstOrDefault() is LeafBlock { Inline.FirstChild: TaskList };
            var marker = CreateTextBlock();
            marker.Text = task ? string.Empty : list.IsOrdered ? $"{number++}{list.OrderedDelimiter}" : "•";
            marker.MinWidth = task ? 0 : 14;
            marker.HorizontalAlignment = HorizontalAlignment.Right;
            var body = RenderBlocks(item);
            Grid.SetColumn(body, 1);
            row.Children.Add(marker);
            row.Children.Add(body);
            panel.Children.Add(row);
        }

        return panel;
    }

    private ScrollViewer RenderTable(Table table)
    {
        var rows = table.OfType<TableRow>().ToArray();
        var columns = Math.Max(table.ColumnDefinitions.Count,
            rows.Select(row => row.OfType<TableCell>().Sum(cell => Math.Max(1, cell.ColumnSpan))).DefaultIfEmpty(1)
                .Max());
        var grid = new Grid();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        var occupied = new HashSet<(int Row, int Column)>();
        for (var row = 0; row < rows.Length; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var column = 0;
            foreach (var cell in rows[row].OfType<TableCell>())
            {
                while (occupied.Contains((row, column))) column++;
                if (cell.ColumnIndex >= 0) column = Math.Max(column, cell.ColumnIndex);
                var span = Math.Clamp(cell.ColumnSpan, 1, columns - Math.Min(column, columns - 1));
                var rowSpan = Math.Clamp(cell.RowSpan, 1, rows.Length - row);
                var body = RenderBlocks(cell);
                foreach (var text in body.Children.OfType<MarkdownTextBlock>())
                {
                    text.MaxWidth = 440;
                    if (rows[row].IsHeader) text.FontWeight = FontWeight.SemiBold;
                    if (column < table.ColumnDefinitions.Count)
                        text.TextAlignment = table.ColumnDefinitions[column].Alignment switch
                        {
                            TableColumnAlign.Center => TextAlignment.Center,
                            TableColumnAlign.Right => TextAlignment.Right,
                            _ => TextAlignment.Left
                        };
                }

                var frame = new Border
                {
                    BorderBrush = Brush("RokatBorderBrush"),
                    BorderThickness = new Thickness(0, 0, column + span < columns ? 1 : 0,
                        row + rowSpan < rows.Length ? 1 : 0),
                    Background = rows[row].IsHeader ? Brush("RokatSurfaceBrush") : null,
                    Padding = new Thickness(10, 7),
                    Child = body,
                    MinWidth = 56
                };
                Grid.SetRow(frame, row);
                Grid.SetColumn(frame, column);
                Grid.SetColumnSpan(frame, span);
                Grid.SetRowSpan(frame, rowSpan);
                grid.Children.Add(frame);
                for (var r = row; r < row + rowSpan; r++)
                    for (var c = column; c < column + span; c++)
                        occupied.Add((r, c));
                column += span;
            }
        }

        var tableFrame = new Border
        {
            Child = grid,
            Background = Brush("RokatInsetBrush"),
            BorderBrush = Brush("RokatBorderBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        tableFrame.Bind(Border.CornerRadiusProperty, markdownOwner.GetResourceObservable("ControlCornerRadius"));
        return new ScrollViewer
        {
            Content = tableFrame,
            Margin = new Thickness(0, 3),
            Classes = { "markdownHorizontalScroll" },
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
    }

    private Border RenderAlert(AlertBlock alert)
    {
        var kind = alert.Kind.ToString().ToUpperInvariant();
        var brush = kind switch
        {
            "TIP" => "RokatSuccessBrush",
            "WARNING" => "RokatWarningBrush",
            "CAUTION" => "RokatDangerBrush",
            _ => "RokatAccentTextBrush"
        };
        var body = RenderBlocks(alert);
        var header = CreateTextBlock();
        var labelKey = kind switch
        {
            "TIP" => "MarkdownAlertTip",
            "IMPORTANT" => "MarkdownAlertImportant",
            "WARNING" => "UiWarning",
            "CAUTION" => "MarkdownAlertCaution",
            _ => "MarkdownAlertNote"
        };
        LocalizeHeader(header, labelKey);
        return RenderCallout(body, header, brush, kind switch
        {
            "TIP" => LucideIconKind.Lightbulb,
            "IMPORTANT" => LucideIconKind.CircleExclamationPoint,
            "WARNING" => LucideIconKind.TriangleExclamationPoint,
            "CAUTION" => LucideIconKind.OctagonExclamationPoint,
            _ => LucideIconKind.Info
        });
    }

    private static void LocalizeHeader(MarkdownTextBlock header, string key)
    {
        header.Bind(TextBlock.TextProperty, CompiledBinding.Create((LocalizationService service) => service.Culture,
            source: LocalizationService.Current,
            converter: new FuncValueConverter<CultureInfo, string>(_ => Strings.Get(key))));
    }

    private Border RenderCallout(StackPanel body, MarkdownTextBlock header, string brush, LucideIconKind icon)
    {
        header.FontWeight = FontWeight.SemiBold;
        header.Foreground = Brush(brush);
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*"), ColumnSpacing = 7 };
        heading.Children.Add(new LucideIcon
        {
            Kind = icon,
            Size = 16,
            Foreground = Brush(brush),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        });
        Grid.SetColumn(header, 1);
        heading.Children.Add(header);
        body.Spacing = 7;
        body.Children.Insert(0, heading);
        return Frame(body, brush, true);
    }

    private StackPanel RenderFootnotes()
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        var backlinkTargets = new List<(RenderedFootnote Note, MarkdownTextBlock Text)>();
        panel.Children.Add(new Border
        { Height = 1, Background = Brush("RokatBorderBrush"), Margin = new Thickness(0, 0, 0, 3) });
        // Rendering a definition may introduce a reference to another definition.
        // Iterate by index so those notes are appended once in discovery order.
        for (var index = 0; index < _references!.RenderedNotes.Count; index++)
        {
            var rendered = _references.RenderedNotes[index];
            var footnote = rendered.Definition;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
            var label = CreateTextBlock();
            label.Text = $"{rendered.Order}.";
            var content = RenderBlocks(footnote);
            var backlinks = CreateTextBlock();
            backlinkTargets.Add((rendered, backlinks));
            content.Children.Add(backlinks);
            Grid.SetColumn(content, 1);
            row.Children.Add(label);
            row.Children.Add(content);
            _anchors["fn:" + footnote.Label] = row;
            _anchors["fn-" + rendered.Order] = row;
            panel.Children.Add(row);
        }

        foreach (var (note, text) in backlinkTargets)
            foreach (var reference in note.References)
            {
                if (text.Inlines!.Count > 0) text.Inlines.Add(new Run(" "));
                var backlink = Link("#fnref:" + note.Definition.Label + ":" + reference, "↩")!;
                backlink.Inlines.Add(new Run("↩"));
                text.Inlines.Add(backlink);
            }

        return panel;
    }

    private Border Frame(Control content, string border, bool filled)
    {
        var inner = new Border
        {
            BorderBrush = Brush(border),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(12, filled ? 10 : 3),
            Child = content
        };
        if (!filled)
        {
            inner.Margin = new Thickness(0, 3);
            return inner;
        }

        var frame = new Border
        {
            Child = inner,
            Margin = new Thickness(0, 3),
            Background = Brush("RokatInsetBrush"),
            BorderBrush = Brush("RokatBorderBrush"),
            BorderThickness = new Thickness(1)
        };
        frame.Bind(Border.CornerRadiusProperty, markdownOwner.GetResourceObservable("ControlCornerRadius"));
        return frame;
    }

    private MarkdownTextBlock CreateTextBlock()
    {
        var text = new MarkdownTextBlock(NavigateFragment)
        {
            TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent
        };
        text.Bind(TextBlock.FontSizeProperty,
            CompiledBinding.Create((SafeMarkdownView owner) => owner.FontSize, source: markdownOwner));
        text.Bind(TextBlock.ForegroundProperty,
            CompiledBinding.Create((SafeMarkdownView owner) => owner.Foreground, source: markdownOwner));
        text.Bind(TextBlock.LineHeightProperty, markdownOwner.GetResourceObservable("RokatChatLineHeight"));
        return text;
    }

    private void ScaleText(MarkdownTextBlock text, double factor)
    {
        text.ClearValue(TextBlock.LineHeightProperty);
        text.Bind(TextBlock.FontSizeProperty, CompiledBinding.Create((SafeMarkdownView owner) => owner.FontSize,
            source: markdownOwner, converter: new FuncValueConverter<double, double>(size => size * factor)));
    }

    private IBrush Brush(string key)
    {
        return markdownOwner.TryFindResource(key, markdownOwner.ActualThemeVariant, out var resource) && resource is IBrush brush
            ? brush
            : Brushes.Transparent;
    }

    private Control Image(string url, string alternative)
    {
        if (!markdownOwner.IsReadOnlyPreview &&
            SafeMarkdownRenderer.IsSafeLink(url, out var address) && address?.Scheme is "http" or "https")
            return new MarkdownImageCard(address, alternative);
        var text = CreateTextBlock();
        text.Text = alternative;
        return text;
    }

    private void ApplyAttributes(MarkdownObject node, Control control)
    {
        var attributes = node.TryGetAttributes();
        if (!string.IsNullOrEmpty(attributes?.Id)) _anchors.TryAdd(attributes.Id, control);
        if (attributes?.Properties is null) return;
        foreach (var (name, value) in attributes.Properties)
            if (name.Equals("title", StringComparison.OrdinalIgnoreCase)) ToolTip.SetTip(control, value);
            else ApplyHtmlAttribute(control, name, value);
    }

    private bool NavigateFragment(string fragment)
    {
        var anchor = Uri.UnescapeDataString(fragment.TrimStart('#'));
        if (!_anchors.TryGetValue(anchor, out var control)) return false;
        foreach (var expander in control.GetLogicalAncestors().OfType<Expander>()) expander.IsExpanded = true;
        Dispatcher.UIThread.Post(() => control.BringIntoView(), DispatcherPriority.Loaded);
        return true;
    }

    private static string HeadingAnchor(string text)
    {
        return string.Join('-', text.ToLowerInvariant().Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    private DocumentReferences CaptureReferences(MarkdownDocument document)
    {
        var definitions = new List<string>();
        var notes = new Dictionary<string, Footnote>(StringComparer.OrdinalIgnoreCase);
        if (document.GetLinkReferenceDefinitions(false) is { } references)
            foreach (var definition in references.OfType<LinkReferenceDefinition>())
            {
                var end = definition.Span.End;
                if (definition is FootnoteLinkReferenceDefinition { Footnote.Label: { } label } footnote)
                {
                    notes.TryAdd(label, footnote.Footnote);
                    end = Math.Max(end, footnote.Footnote.Span.End);
                }

                if (definition.Span.Start >= 0 && end >= definition.Span.Start && end < markdownSource.Length)
                    definitions.Add(markdownSource[definition.Span.Start..(end + 1)]);
            }

        if (document.GetAbbreviations() is { } abbreviations)
            definitions.AddRange(abbreviations.Values.Select(abbreviation =>
                $"*[{abbreviation.Label}]: {abbreviation.Text}"));
        return new DocumentReferences(definitions.Count == 0 ? string.Empty : "\n\n" + string.Join("\n\n", definitions),
            notes);
    }

    private (int Order, int Index) FootnoteIdentity(FootnoteLink link)
    {
        var label = link.Footnote.Label ?? string.Empty;
        if (_references is null || link.IsBackLink) return (link.Footnote.Order, link.Index);
        if (!_references.NotesByLabel.TryGetValue(label, out var rendered))
        {
            var definition = _references.Footnotes.TryGetValue(label, out var original) ? original : link.Footnote;
            rendered = new RenderedFootnote(definition, _references.RenderedNotes.Count + 1, []);
            _references.NotesByLabel.Add(label, rendered);
            _references.RenderedNotes.Add(rendered);
        }

        var reference = ++_references.NextReferenceIndex;
        rendered.References.Add(reference);
        return (rendered.Order, reference);
    }

    /// <summary>Shares immutable definition text and render-local footnote identities across native HTML wrappers.</summary>
    private sealed class DocumentReferences(string suffix, Dictionary<string, Footnote> footnotes)
    {
        public string Suffix { get; } = suffix;
        public Dictionary<string, Footnote> Footnotes { get; } = footnotes;
        public Dictionary<string, RenderedFootnote> NotesByLabel { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<RenderedFootnote> RenderedNotes { get; } = [];
        public int NextReferenceIndex { get; set; }
    }

    private sealed record RenderedFootnote(Footnote Definition, int Order, List<int> References);

    /// <summary>Bounds recursion and total rendering work across Markdown and reparsed HTML fragments.</summary>
    private sealed class RenderBudget
    {
        private int _depth;
        private int _remaining = 16384;

        public RenderDepth Enter()
        {
            Consume();
            if (_depth >= 64) throw new MarkdownRenderLimitException();
            _depth++;
            return new RenderDepth(this);
        }

        public void Consume()
        {
            if (--_remaining < 0) throw new MarkdownRenderLimitException();
        }

        public void Exit()
        {
            _depth--;
        }
    }

    /// <summary>Releases one renderer recursion level when its operation unwinds.</summary>
    private readonly struct RenderDepth(RenderBudget budget) : IDisposable
    {
        public void Dispose()
        {
            budget.Exit();
        }
    }

    /// <summary>Requests plain text fallback before untrusted markup exhausts the process stack or work budget.</summary>
    private sealed class MarkdownRenderLimitException : Exception;
}
