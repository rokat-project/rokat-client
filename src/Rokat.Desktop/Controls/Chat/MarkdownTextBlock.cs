using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Groups selectable text with a native tooltip and an optional document anchor.</summary>
internal class MarkdownHintSpan : Span
{
    public string? Title { get; set; }
    public string? Anchor { get; set; }
}

/// <summary>Marks a selectable Unicode run for hit testing without an extra inline container.</summary>
internal sealed class MarkdownEmojiRun(string symbol) : Run(symbol);

/// <summary>Shares mouse and keyboard activation across the selectable ranges of one paragraph.</summary>
internal abstract class MarkdownActionSpan : MarkdownHintSpan;

/// <summary>Marks a selectable range as a validated external or document-local link.</summary>
internal sealed class MarkdownLinkSpan : MarkdownActionSpan
{
    public required string Target { get; init; }
}

/// <summary>Associates a rendered name with its profile without introducing a launchable URI.</summary>
internal sealed class MarkdownProfileSpan : MarkdownActionSpan
{
    public required ProfileMention Mention { get; init; }
}

/// <summary>Requests the profile card anchored to the activated paragraph.</summary>
internal sealed class ProfileMentionEventArgs(ProfileMention mention)
    : RoutedEventArgs(MarkdownTextBlock.ProfileMentionRequestedEvent)
{
    public ProfileMention Mention { get; } = mention;
}

/// <summary>Opens links through text hit testing while keeping the entire paragraph selectable.</summary>
internal sealed class MarkdownTextBlock(Func<string, bool>? navigateFragment = null) : SelectableTextBlock
{
    internal static readonly RoutedEvent<ProfileMentionEventArgs> ProfileMentionRequestedEvent =
        RoutedEvent.Register<MarkdownTextBlock, ProfileMentionEventArgs>("ProfileMentionRequested", RoutingStrategies.Bubble);

    private static readonly Cursor LinkCursor = new(StandardCursorType.Hand);
    private Inline? _hovered;
    private MarkdownActionSpan? _pressed;
    private MarkdownActionSpan? _keyboardLink;
    private Point _pressPosition;
    private bool _plainActivationPressed;

    internal Action? ActivatePlainText { get; set; }

    static MarkdownTextBlock()
    {
        CopyingToClipboardEvent.AddClassHandler<MarkdownTextBlock>(OnCopying);
    }

    private static void OnCopying(object? sender, RoutedEventArgs args)
    {
        if (args.Handled || sender is not SelectableTextBlock block) return;
        var selected = block.SelectedText;
        var text = GetClipboardSelection(block.Inlines, Math.Min(block.SelectionStart, block.SelectionEnd), selected);
        if (text == selected) return;
        args.Handled = true;
        _ = CopySelectionAsync(block, text);
    }

    private static async Task CopySelectionAsync(SelectableTextBlock block, string text)
    {
        try
        {
            await block.TryWriteClipboardTextAsync(text);
        }
        catch (Exception)
        {
            // Clipboard access can be temporarily unavailable while another application owns it.
        }
    }

    /// <summary>Converts selected embedded emoji to names while preserving surrounding text.</summary>
    internal static string GetClipboardSelection(InlineCollection? inlines, int start, string selection)
    {
        if (inlines is null || !selection.Contains('\uFFFC')) return selection;
        var result = new StringBuilder(selection.Length);
        var offset = 0;
        var copied = 0;
        AppendEmojiNames(inlines, start, selection, result, ref offset, ref copied);
        return copied == 0 ? selection : result.Append(selection.AsSpan(copied)).ToString();
    }

    private static void AppendEmojiNames(InlineCollection inlines, int start, string selection,
        StringBuilder result, ref int offset, ref int copied)
    {
        foreach (var inline in inlines)
        {
            if (inline is Span span)
            {
                if (span.Inlines is { } children)
                    AppendEmojiNames(children, start, selection, result, ref offset, ref copied);
                continue;
            }

            var index = offset - start;
            if (inline is InlineUIContainer { Child: ChatEmojiView { Emoji: { } key } emoji } &&
                index >= 0 && index < selection.Length && selection[index] == '\uFFFC')
            {
                var name = ServerEmojiText.ForClipboard(key, emoji.Catalog);
                result.Append(selection.AsSpan(copied, index - copied)).Append(name);
                copied = index + 1;
            }

            offset += InlineLength(inline);
        }
    }

    public IEnumerable<string> AnchorNames => EnumerateSpans(Inlines).Select(span => span.Anchor).OfType<string>();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _pressed = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1
            ? FindSpan(e.GetPosition(this)) as MarkdownActionSpan
            : null;
        _pressPosition = e.GetPosition(this);
        _keyboardLink = null;
        _plainActivationPressed = false;
        if (ActivatePlainText is not null && _pressed is null && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _plainActivationPressed = e.ClickCount == 1;
            SetCurrentValue(SelectionStartProperty, 0);
            SetCurrentValue(SelectionEndProperty, 0);
            Focus(NavigationMethod.Pointer);
            if (_plainActivationPressed) e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        base.OnPointerPressed(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _plainActivationPressed = false;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_plainActivationPressed)
        {
            _plainActivationPressed = false;
            if (ReferenceEquals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
            var position = e.GetPosition(this);
            var movement = position - _pressPosition;
            e.Handled = true;
            if (e.InitialPressMouseButton == MouseButton.Left &&
                movement.X * movement.X + movement.Y * movement.Y <= 16 &&
                new Rect(Bounds.Size).Contains(position) && FindSpan(position) is not MarkdownActionSpan)
                ActivatePlainText?.Invoke();
            return;
        }

        base.OnPointerReleased(e);
        var pressed = _pressed;
        _pressed = null;
        var releasePosition = e.GetPosition(this);
        var delta = releasePosition - _pressPosition;
        if (pressed is null || e.InitialPressMouseButton != MouseButton.Left ||
            SelectionStart != SelectionEnd || delta.X * delta.X + delta.Y * delta.Y > 16 ||
            !ReferenceEquals(pressed, FindSpan(releasePosition))) return;
        e.Handled = true;
        _ = OpenLinkAsync(pressed);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var (hint, emoji) = FindHit(e.GetPosition(this));
        var hovered = (Inline?)emoji ?? hint;
        if (ReferenceEquals(hovered, _hovered)) return;
        _hovered = hovered;
        Cursor = hint is MarkdownActionSpan ? LinkCursor : null;
        ToolTip.SetTip(this, emoji?.Text is { } symbol
            ? RokatEmojiText.CreateTooltip(this, EmojiShortcodes.GetName(symbol))
            : hint?.Title);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = null;
        Cursor = null;
        ToolTip.SetTip(this, null);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!(ReferenceEquals(e.NewFocusedElement, this) && e.NavigationMethod == NavigationMethod.Tab)) return;

        var links = EnumerateSpans(Inlines).OfType<MarkdownActionSpan>();
        SelectKeyboardLink(e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? links.LastOrDefault()
            : links.FirstOrDefault());
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        _keyboardLink = null;
        base.OnLostFocus(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when _keyboardLink is not null:
                e.Handled = true;
                _ = OpenLinkAsync(_keyboardLink);
                return;
            case Key.Enter or Key.Space when _keyboardLink is null && ActivatePlainText is not null &&
                                             e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                ActivatePlainText();
                return;
            case Key.Tab when _keyboardLink is not null && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                var links = EnumerateSpans(Inlines).OfType<MarkdownActionSpan>().ToArray();
                var next = Array.IndexOf(links, _keyboardLink) + (e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
                if (next < 0 || next >= links.Length) break;
                SelectKeyboardLink(links[next]);
                e.Handled = true;
                return;
            case Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End:
                _keyboardLink = null;
                break;
        }

        base.OnKeyDown(e);
    }

    private void SelectKeyboardLink(MarkdownActionSpan? link)
    {
        _keyboardLink = link;
        if (link is null) return;
        var offset = 0;
        if (!TryGetSpanRange(Inlines, link, ref offset, out var start, out var length)) return;
        SetCurrentValue(SelectionStartProperty, start);
        SetCurrentValue(SelectionEndProperty, start + length);
    }

    private static bool TryGetSpanRange(InlineCollection? inlines, Span target, ref int offset,
        out int start, out int length)
    {
        start = length = 0;
        if (inlines is null) return false;
        foreach (var inline in inlines)
            if (inline is Span span)
            {
                if (ReferenceEquals(span, target))
                {
                    start = offset;
                    var end = offset;
                    TryGetSpanRange(span.Inlines, target, ref end, out _, out _);
                    length = end - offset;
                    return true;
                }

                if (TryGetSpanRange(span.Inlines, target, ref offset, out start, out length)) return true;
            }
            else
            {
                offset += InlineLength(inline);
            }

        return false;
    }

    private async Task OpenLinkAsync(MarkdownActionSpan action)
    {
        if (action is MarkdownProfileSpan profile)
        {
            RaiseEvent(new ProfileMentionEventArgs(profile.Mention));
            return;
        }
        if (action is not MarkdownLinkSpan { Target: var target }) return;
        if (target.StartsWith('#'))
        {
            navigateFragment?.Invoke(target);
            return;
        }

        if (ContentLinkParser.TryParse(target, out var contentLink))
        {
            await RokatContentLinks.OpenAsync(this, contentLink!);
            return;
        }

        if (!SafeMarkdownRenderer.IsSafeLink(target, out var uri) || uri is null ||
            TopLevel.GetTopLevel(this) is not { } topLevel) return;
        await topLevel.LaunchUriIfAvailableAsync(uri);
    }

    private MarkdownHintSpan? FindSpan(Point point) => FindHit(point).Hint;

    private (MarkdownHintSpan? Hint, MarkdownEmojiRun? Emoji) FindHit(Point point)
    {
        if (Inlines is not { Count: > 0 }) return default;
        var local = point - new Vector(Padding.Left, Padding.Top);
        var hit = TextLayout.HitTestPoint(local);
        var offset = 0;
        var result = FindHit(Inlines, hit.CharacterHit.FirstCharacterIndex, ref offset, null);
        if (result == default) return default;
        // Avalonia 12 reports IsInside using line-relative height with a document-relative Y.
        // Character rectangles correctly include preceding lines and aligned text offsets.
        foreach (var rectangle in TextLayout.HitTestTextRange(hit.CharacterHit.FirstCharacterIndex,
                     Math.Max(1, hit.CharacterHit.TrailingLength)))
            if (rectangle.Contains(local))
                return result;
        return default;
    }

    private static (MarkdownHintSpan? Hint, MarkdownEmojiRun? Emoji) FindHit(InlineCollection? inlines,
        int position, ref int offset, MarkdownHintSpan? parent)
    {
        if (inlines is null) return default;
        foreach (var inline in inlines)
        {
            if (inline is Span span)
            {
                var found = FindHit(span.Inlines, position, ref offset,
                    parent is MarkdownActionSpan ? parent : span as MarkdownHintSpan ?? parent);
                if (offset > position) return found;
                continue;
            }

            var length = InlineLength(inline);
            offset += length;
            if (position < offset) return (parent, inline as MarkdownEmojiRun);
        }

        return default;
    }

    private static int InlineLength(Inline inline)
    {
        return inline switch
        {
            Run run => run.Text?.Length ?? 0,
            LineBreak => Environment.NewLine.Length,
            _ => 1
        };
    }

    private static IEnumerable<MarkdownHintSpan> EnumerateSpans(InlineCollection? inlines)
    {
        if (inlines is null) yield break;
        foreach (var inline in inlines)
        {
            if (inline is MarkdownHintSpan hint) yield return hint;
            if (inline is not Span span) continue;
            foreach (var child in EnumerateSpans(span.Inlines)) yield return child;
        }
    }
}
