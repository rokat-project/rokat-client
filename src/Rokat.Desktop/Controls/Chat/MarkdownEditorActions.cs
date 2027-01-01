using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Identifies the Markdown insertion or formatting operation shared by toolbar and keyboard commands.</summary>
public enum MarkdownEditorAction
{
    Bold,
    Italic,
    Strikethrough,
    Inserted,
    Highlight,
    Subscript,
    Superscript,
    InlineCode,
    CodeBlock,
    Quote,
    Heading1,
    Heading2,
    Heading3,
    Heading4,
    Heading5,
    Heading6,
    BulletList,
    OrderedList,
    TaskList,
    Indent,
    Outdent,
    Link,
    Image,
    SvgImage,
    Table,
    HorizontalRule,
    AlertCustom,
    AlertNote,
    AlertTip,
    AlertImportant,
    AlertWarning,
    AlertCaution,
    Footnote,
    Abbreviation,
    DefinitionList,
    Citation,
    Figure,
    Footer,
    Container,
    Emoji,
    HardBreak,
    Escape,
    Underline,
    Keyboard,
    Details,
    AlignLeft,
    AlignCenter,
    AlignRight,
    DirectionLtr,
    DirectionRtl,
    Media
}

/// <summary>Edits Markdown through the TextBox selection API so native undo, draft binding, and caret behavior are preserved.</summary>
public static partial class MarkdownEditorActions
{
    private static readonly (ShortcutAction Shortcut, MarkdownEditorAction Action)[] KeyboardActions =
    [
        (ShortcutAction.MarkdownBold, MarkdownEditorAction.Bold),
        (ShortcutAction.MarkdownItalic, MarkdownEditorAction.Italic),
        (ShortcutAction.MarkdownInlineCode, MarkdownEditorAction.InlineCode),
        (ShortcutAction.MarkdownLink, MarkdownEditorAction.Link),
        (ShortcutAction.MarkdownStrikethrough, MarkdownEditorAction.Strikethrough),
        (ShortcutAction.MarkdownCodeBlock, MarkdownEditorAction.CodeBlock),
        (ShortcutAction.MarkdownQuote, MarkdownEditorAction.Quote),
        (ShortcutAction.MarkdownBulletList, MarkdownEditorAction.BulletList),
        (ShortcutAction.MarkdownOrderedList, MarkdownEditorAction.OrderedList),
        (ShortcutAction.MarkdownTaskList, MarkdownEditorAction.TaskList),
        (ShortcutAction.MarkdownHeading1, MarkdownEditorAction.Heading1),
        (ShortcutAction.MarkdownHeading2, MarkdownEditorAction.Heading2),
        (ShortcutAction.MarkdownHeading3, MarkdownEditorAction.Heading3),
        (ShortcutAction.MarkdownHeading4, MarkdownEditorAction.Heading4),
        (ShortcutAction.MarkdownHeading5, MarkdownEditorAction.Heading5),
        (ShortcutAction.MarkdownHeading6, MarkdownEditorAction.Heading6),
        (ShortcutAction.MarkdownIndent, MarkdownEditorAction.Indent),
        (ShortcutAction.MarkdownOutdent, MarkdownEditorAction.Outdent)
    ];

    internal static (TextValue Label, ShortcutAction? Shortcut) GetCommandLabel(MarkdownEditorAction action)
    {
        foreach (var binding in KeyboardActions)
            if (binding.Action == action)
                return (ShortcutCatalog.All[binding.Shortcut].Label, binding.Shortcut);
        return (TextValue.Resource("Markdown" + action), null);
    }

    internal static bool TryHandleKeyDown(TextBox editor, MarkdownFormattingBar? formatting, KeyEventArgs args)
    {
        if (args.Handled || !editor.IsEffectivelyEnabled || editor.IsReadOnly ||
            formatting is not { IsFormattingAllowed: true }) return false;
        if (!ShortcutBindings.Matches(ShortcutAction.ToggleMarkdownPreview, args))
            return TryHandleKeyDown(editor, args);

        formatting.TogglePreview();
        args.Handled = true;
        return true;
    }

    private static bool TryHandleKeyDown(TextBox editor, KeyEventArgs args)
    {
        if (args.Handled) return false;
        MarkdownEditorAction? action = null;
        foreach (var binding in KeyboardActions)
        {
            if (!ShortcutBindings.Matches(binding.Shortcut, args)) continue;
            action = binding.Action;
            break;
        }
        if (action is null || !Apply(editor, action.Value)) return false;
        args.Handled = true;
        return true;
    }

    public static bool Apply(TextBox editor, MarkdownEditorAction action)
    {
        if (!editor.IsEffectivelyEnabled || editor.IsReadOnly) return false;
        switch (action)
        {
            case MarkdownEditorAction.Bold: Wrap(editor, "**", "**"); break;
            case MarkdownEditorAction.Italic: Wrap(editor, "*", "*"); break;
            case MarkdownEditorAction.Strikethrough: Wrap(editor, "~~", "~~"); break;
            case MarkdownEditorAction.Inserted: Wrap(editor, "++", "++"); break;
            case MarkdownEditorAction.Highlight: Wrap(editor, "==", "=="); break;
            case MarkdownEditorAction.Subscript: Wrap(editor, "~", "~"); break;
            case MarkdownEditorAction.Superscript: Wrap(editor, "^", "^"); break;
            case MarkdownEditorAction.Underline: Wrap(editor, "<u>", "</u>"); break;
            case MarkdownEditorAction.Keyboard: Wrap(editor, "<kbd>", "</kbd>"); break;
            case MarkdownEditorAction.InlineCode:
                var selectedCode = editor.SelectedText;
                var openingTicks = BoundaryRun(selectedCode, 0, 1, '`');
                var closingTicks = BoundaryRun(selectedCode, selectedCode.Length - 1, -1, '`');
                var hasCodeDelimiters = openingTicks > 0 && openingTicks == closingTicks &&
                                        selectedCode.Length > openingTicks + closingTicks;
                var ticks = new string('`',
                    hasCodeDelimiters ? openingTicks : Math.Max(1, LongestRun(selectedCode, '`') + 1));
                var padding = !hasCodeDelimiters && (selectedCode.StartsWith('`') || selectedCode.EndsWith('`'))
                    ? " "
                    : "";
                Wrap(editor, ticks + padding, padding + ticks);
                break;
            case MarkdownEditorAction.CodeBlock:
                var codeLines = Lines(editor);
                var codeContent = (editor.Text ?? "")[codeLines.Start..codeLines.End];
                var fence = new string('`', Math.Max(3, LongestRun(codeContent, '`') + 1));
                Template(editor, fence + "text\n", "\n" + fence, true, "MarkdownCodePlaceholder");
                break;
            case MarkdownEditorAction.Quote: Prefix(editor, "> ", QuotePrefixRegex(), bareWhenEmpty: true); break;
            case MarkdownEditorAction.Heading1:
            case MarkdownEditorAction.Heading2:
            case MarkdownEditorAction.Heading3:
            case MarkdownEditorAction.Heading4:
            case MarkdownEditorAction.Heading5:
            case MarkdownEditorAction.Heading6:
                var heading = new string('#', action - MarkdownEditorAction.Heading1 + 1) + " ";
                Prefix(editor, heading, HeadingPrefixRegex(), heading);
                break;
            case MarkdownEditorAction.BulletList: ListPrefix(editor, false); break;
            case MarkdownEditorAction.OrderedList: ListPrefix(editor, true); break;
            case MarkdownEditorAction.TaskList: Prefix(editor, "- [ ] ", TaskPrefixRegex(), bareWhenEmpty: true); break;
            case MarkdownEditorAction.Indent: Indent(editor, false); break;
            case MarkdownEditorAction.Outdent: Indent(editor, true); break;
            case MarkdownEditorAction.Link: InsertLink(editor); break;
            case MarkdownEditorAction.Image: Template(editor, "![", "](https://example.com/image.png)"); break;
            case MarkdownEditorAction.SvgImage: Template(editor, "![", "](https://example.com/image.svg)"); break;
            case MarkdownEditorAction.Media:
                Template(editor, "![", "](https://www.youtube.com/watch?v=VIDEO_ID)"); break;
            case MarkdownEditorAction.Table:
                Template(editor, "| ", " | " + Label("MarkdownColumnPlaceholder") + " |\n| --- | --- |\n| " +
                                       Label("MarkdownCellPlaceholder") + " | " + Label("MarkdownCellPlaceholder") +
                                       " |", true,
                    "MarkdownColumnPlaceholder");
                break;
            case MarkdownEditorAction.HorizontalRule: Insert(editor, "---", true); break;
            case MarkdownEditorAction.AlertCustom:
                var customTitle = Label("MarkdownAlertTitlePlaceholder");
                var customLines = Lines(editor);
                var customBody = (editor.Text ?? "")[customLines.Start..customLines.End];
                var customFence = new string(':', Math.Max(3, LongestRun(customBody, ':') + 1));
                Template(editor, customFence + " note " + customTitle + "\n\n", "\n" + customFence, true);
                // Keep the selected text as the body; invite editing the title first.
                var customTitleEnd = editor.SelectionStart - 2 * Newline(editor).Length;
                editor.SelectionStart = customTitleEnd - customTitle.Length;
                editor.SelectionEnd = customTitleEnd;
                break;
            case MarkdownEditorAction.AlertNote:
            case MarkdownEditorAction.AlertTip:
            case MarkdownEditorAction.AlertImportant:
            case MarkdownEditorAction.AlertWarning:
            case MarkdownEditorAction.AlertCaution:
                var alert = action switch
                {
                    MarkdownEditorAction.AlertTip => "TIP",
                    MarkdownEditorAction.AlertImportant => "IMPORTANT",
                    MarkdownEditorAction.AlertWarning => "WARNING",
                    MarkdownEditorAction.AlertCaution => "CAUTION",
                    _ => "NOTE"
                };
                Template(editor, "> [!" + alert + "]\n> ", "", true, quoteLines: true);
                break;
            case MarkdownEditorAction.Footnote:
                Footnote(editor);
                break;
            case MarkdownEditorAction.Abbreviation:
                Template(editor, "ABBR\n\n*[ABBR]: ", "", true, "MarkdownDefinitionPlaceholder");
                break;
            case MarkdownEditorAction.DefinitionList:
                Template(editor, Label("MarkdownTermPlaceholder") + "\n: ", "", true, "MarkdownDefinitionPlaceholder");
                break;
            case MarkdownEditorAction.Citation: Wrap(editor, "\"\"", "\"\""); break;
            case MarkdownEditorAction.Figure:
                Template(editor, "^^^\n", "\n^^^ " + Label("MarkdownCaptionPlaceholder"), true);
                break;
            case MarkdownEditorAction.Footer:
                Prefix(editor, "^^ ", FooterPrefixRegex());
                break;
            case MarkdownEditorAction.Container:
                Template(editor, "::: note\n", "\n:::", true);
                break;
            case MarkdownEditorAction.Details:
                Template(editor, "<details>\n<summary>" + Label("MarkdownSummaryPlaceholder") + "</summary>\n\n",
                    "\n\n</details>", true);
                break;
            case MarkdownEditorAction.AlignLeft:
            case MarkdownEditorAction.AlignCenter:
            case MarkdownEditorAction.AlignRight:
                var alignment = action switch
                {
                    MarkdownEditorAction.AlignCenter => "center",
                    MarkdownEditorAction.AlignRight => "right",
                    _ => "left"
                };
                Template(editor, "<div align=\"" + alignment + "\">\n\n", "\n\n</div>", true);
                break;
            case MarkdownEditorAction.DirectionLtr:
            case MarkdownEditorAction.DirectionRtl:
                Template(editor,
                    "<div dir=\"" + (action == MarkdownEditorAction.DirectionRtl ? "rtl" : "ltr") + "\">\n\n",
                    "\n\n</div>", true);
                break;
            case MarkdownEditorAction.Emoji: Insert(editor, ":smile:", false); break;
            case MarkdownEditorAction.HardBreak: Insert(editor, "\\\n", false); break;
            case MarkdownEditorAction.Escape: Escape(editor); break;
            default: return false;
        }

        editor.Focus();
        return true;
    }

    private static void Wrap(TextBox editor, string before, string after)
    {
        var text = editor.Text ?? "";
        var (start, end) = Selection(editor);
        var selected = text[start..end];
        // A single emphasis marker must not be mistaken for half of a bold/strike pair.
        var singleMarker = before.Length == 1 && before == after && before[0] is '*' or '~';
        var selectedMarkersMatch = !singleMarker ||
                                   (BoundaryRun(selected, 0, 1, before[0]) % 2 == 1 &&
                                    BoundaryRun(selected, selected.Length - 1, -1, before[0]) % 2 == 1);
        if (selected.Length >= before.Length + after.Length && selected.StartsWith(before, StringComparison.Ordinal) &&
            selected.EndsWith(after, StringComparison.Ordinal) && selectedMarkersMatch)
        {
            var content = selected[before.Length..^after.Length];
            Replace(editor, start, end, content, 0, content.Length);
        }
        else if (start >= before.Length && end + after.Length <= text.Length &&
                 text.AsSpan(start - before.Length, before.Length).SequenceEqual(before) &&
                 text.AsSpan(end, after.Length).SequenceEqual(after) &&
                 (!singleMarker || (BoundaryRun(text, start - 1, -1, before[0]) % 2 == 1 &&
                                    BoundaryRun(text, end, 1, before[0]) % 2 == 1)))
        {
            Replace(editor, start - before.Length, end + after.Length, selected, 0, selected.Length);
        }
        else
        {
            var content = selected.Length == 0 ? Label("MarkdownTextPlaceholder") : selected;
            Replace(editor, start, end, before + content + after, before.Length, content.Length);
        }
    }

    private static void Template(TextBox editor, string before, string after, bool block = false,
        string placeholder = "MarkdownTextPlaceholder", bool quoteLines = false)
    {
        var text = editor.Text ?? "";
        var (start, end) = block ? Lines(editor) : Selection(editor);
        var content = end > start ? text[start..end] : Label(placeholder);
        if (quoteLines) content = Normalize(content).Replace("\n", "\n> ", StringComparison.Ordinal);
        before = Normalize(before);
        after = Normalize(after);
        var leading = block && start > 0 ? "\n\n" : "";
        var trailing = block && end < text.Length ? "\n\n" : "";
        var newline = Newline(editor);
        var value = leading + before + content + after + trailing;
        var prefixLength = (leading + before).Replace("\n", newline, StringComparison.Ordinal).Length;
        value = Normalize(value).Replace("\n", newline, StringComparison.Ordinal);
        var selectionLength = Normalize(content).Replace("\n", newline, StringComparison.Ordinal).Length;
        Replace(editor, start, end, value, prefixLength, selectionLength);
    }

    private static void Insert(TextBox editor, string value, bool block)
    {
        // An insertion must not replace the rest of the current line when only the caret or a word was selected.
        var (start, end) = Selection(editor);
        var text = editor.Text ?? "";
        var newline = Newline(editor);
        value = Normalize(value).Replace("\n", newline, StringComparison.Ordinal);
        if (block)
            value = (start > 0 ? newline + newline : "") + value + (end < text.Length ? newline + newline : "");
        Replace(editor, start, end, value, value.Length, 0);
    }

    [GeneratedRegex("^> ?", RegexOptions.CultureInvariant, 50)]
    private static partial Regex QuotePrefixRegex();

    [GeneratedRegex("^#{1,6} +", RegexOptions.CultureInvariant, 50)]
    private static partial Regex HeadingPrefixRegex();

    [GeneratedRegex(@"^[-+*](?:[ \t]+|$)", RegexOptions.CultureInvariant, 50)]
    private static partial Regex BulletPrefixRegex();

    [GeneratedRegex(@"^[0-9]{1,9}[.)](?:[ \t]+|$)", RegexOptions.CultureInvariant, 50)]
    private static partial Regex OrderedPrefixRegex();

    [GeneratedRegex(@"^[-+*] +\[[ xX]\] +", RegexOptions.CultureInvariant, 50)]
    private static partial Regex TaskPrefixRegex();

    [GeneratedRegex(@"^\^\^ ?", RegexOptions.CultureInvariant, 50)]
    private static partial Regex FooterPrefixRegex();

    private static void Prefix(TextBox editor, string prefix, Regex expression, string? exactToggle = null, bool bareWhenEmpty = false)
    {
        var text = editor.Text ?? "";
        var (start, end) = Lines(editor);
        var content = text[start..end];
        if (content.Length == 0)
        {
            if (bareWhenEmpty)
            {
                Replace(editor, start, end, prefix, prefix.Length, 0);
                return;
            }
            content = Label("MarkdownTextPlaceholder");
        }
        var lines = Normalize(content).Split('\n');
        var remove = lines.All(line =>
            exactToggle is null ? expression.IsMatch(line) : line.StartsWith(exactToggle, StringComparison.Ordinal));
        for (var index = 0; index < lines.Length; index++)
        {
            var unprefixed = expression.Replace(lines[index], "", 1);
            lines[index] = remove ? unprefixed : prefix + unprefixed;
        }

        var value = string.Join(Newline(editor), lines);
        Replace(editor, start, end, value, 0, value.Length);
    }

    private static void ListPrefix(TextBox editor, bool numbered)
    {
        var (start, end) = Lines(editor);
        var content = (editor.Text ?? "")[start..end];
        if (content.Length == 0) content = Label("MarkdownTextPlaceholder");
        var lines = Normalize(content).Split('\n');
        var parsed = lines.Select(line =>
        {
            var indent = line.Length - line.TrimStart(' ', '\t').Length;
            var body = line[indent..];
            var ordered = OrderedPrefixRegex().Match(body);
            var bullet = BulletPrefixRegex().Match(body);
            return (Indent: line[..indent], Body: body, Ordered: ordered, Bullet: bullet);
        }).ToArray();
        var remove = parsed.All(line => numbered ? line.Ordered.Success : line.Bullet.Success);
        for (var index = 0; index < parsed.Length; index++)
        {
            var line = parsed[index];
            var match = line.Ordered.Success ? line.Ordered : line.Bullet;
            var body = match.Success ? line.Body[match.Length..] : line.Body;
            lines[index] = line.Indent + (remove ? "" : numbered ? (index + 1) + ". " : "- ") + body;
        }
        var value = string.Join(Newline(editor), lines);
        Replace(editor, start, end, value, 0, value.Length);
    }

    private static void InsertLink(TextBox editor)
    {
        var (start, end) = Selection(editor);
        var text = editor.Text ?? "";
        var label = end > start ? text[start..end] : Label("MarkdownTextPlaceholder");
        const string address = "https://";
        var value = "[" + label + "](" + address + ")";
        Replace(editor, start, end, value, label.Length + 3, address.Length);
    }

    private static void Indent(TextBox editor, bool outdent)
    {
        var (start, end) = Lines(editor);
        var lines = Normalize((editor.Text ?? "")[start..end]).Split('\n');
        var value = string.Join(Newline(editor), lines.Select(line => outdent
            ? line.StartsWith('\t')
                ? line[1..]
                : line[Math.Min(4, line.TakeWhile(character => character == ' ').Count())..]
            : "    " + line));
        Replace(editor, start, end, value, 0, value.Length);
    }

    private static void Escape(TextBox editor)
    {
        var (start, end) = Selection(editor);
        var text = (editor.Text ?? "")[start..end];
        if (text.Length == 0) text = Label("MarkdownTextPlaceholder");
        var value = Regex.Replace(text, @"([\\`*_{}\[\]()#+\-.!|>~^=$])", @"\$1", RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(50));
        Replace(editor, start, end, value, 0, value.Length);
    }

    private static void Footnote(TextBox editor)
    {
        var text = editor.Text ?? "";
        var (start, end) = Selection(editor);
        var id = 1;
        while (text.Contains("[^" + id + "]", StringComparison.Ordinal)) id++;
        var content = end > start ? text[start..end] : Label("MarkdownFootnotePlaceholder");
        content = Normalize(content).Replace("\n", "\n    ", StringComparison.Ordinal)
            .Replace("\n", Newline(editor), StringComparison.Ordinal);
        var prefix = "[^" + id + "]" + text[end..] + Newline(editor) + Newline(editor) + "[^" + id + "]: ";
        Replace(editor, start, text.Length, prefix + content, prefix.Length, content.Length);
    }

    private static void Replace(TextBox editor, int start, int end, string value, int selectStart, int selectLength)
    {
        var text = editor.Text ?? "";
        if (editor.MaxLength > 0 && text.Length - (end - start) + value.Length > editor.MaxLength) return;
        editor.SelectionStart = start;
        editor.SelectionEnd = end;
        editor.SelectedText = value;
        var length = editor.Text?.Length ?? 0;
        var caretStart = Math.Min(start + selectStart, length);
        editor.CaretIndex = Math.Min(caretStart + selectLength, length);
        editor.SelectionStart = caretStart;
        editor.SelectionEnd = Math.Min(caretStart + selectLength, length);
    }

    private static (int Start, int End) Selection(TextBox editor)
    {
        var length = editor.Text?.Length ?? 0;
        return (Math.Clamp(Math.Min(editor.SelectionStart, editor.SelectionEnd), 0, length),
            Math.Clamp(Math.Max(editor.SelectionStart, editor.SelectionEnd), 0, length));
    }

    private static (int Start, int End) Lines(TextBox editor)
    {
        var text = editor.Text ?? "";
        var (start, end) = Selection(editor);
        var last = end > start ? end - 1 : end;
        if (end > start && text[end - 1] == '\n')
        {
            last = end - 2;
            if (last >= start && text[last] == '\r') last--;
        }

        // Selecting only an empty line's CRLF must not move its end into the preceding line.
        last = Math.Max(start, last);
        while (start > 0 && text[start - 1] != '\n') start--;
        var nextNewline = text.IndexOf('\n', Math.Clamp(last, 0, text.Length));
        end = nextNewline < 0 ? text.Length : nextNewline;
        if (end > start && text[end - 1] == '\r') end--;
        return (start, end);
    }

    private static string Newline(TextBox editor)
    {
        return editor.NewLine;
    }

    private static string Normalize(string value)
    {
        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static string Label(string key)
    {
        return LocalizationService.Current.Render(TextValue.Resource(key));
    }

    private static int LongestRun(string text, char character)
    {
        var longest = 0;
        var current = 0;
        foreach (var value in text)
        {
            current = value == character ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private static int BoundaryRun(string text, int index, int direction, char character)
    {
        var length = 0;
        while (index >= 0 && index < text.Length && text[index] == character)
        {
            length++;
            index += direction;
        }

        return length;
    }
}
