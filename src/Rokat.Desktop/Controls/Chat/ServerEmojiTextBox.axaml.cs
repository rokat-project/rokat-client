using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Edits Unicode text and, when a channel catalog is available, indivisible server emoji IDs.</summary>
public sealed partial class ServerEmojiTextBox : TextBox
{
    public static readonly StyledProperty<ServerEmojiCatalogViewModel?> CatalogProperty =
        AvaloniaProperty.Register<ServerEmojiTextBox, ServerEmojiCatalogViewModel?>(nameof(Catalog));

    public static readonly DirectProperty<ServerEmojiTextBox, bool> IsResolvingEmojiProperty =
        AvaloniaProperty.RegisterDirect<ServerEmojiTextBox, bool>(nameof(IsResolvingEmoji), box => box.IsResolvingEmoji);

    private ServerEmojiCatalogViewModel? _loading;
    private string? _pendingPrefix;
    private string? _pendingOverflow;
    private int _pendingStart;
    private bool _isResolvingEmoji;
    private TaskCompletionSource<bool>? _pendingSubmit;

    public bool IsResolvingEmoji => _isResolvingEmoji;

    static ServerEmojiTextBox()
    {
        // Native word movement and double-click selection operate on the underlying string.
        // Retain TextBox's bounds and CRLF rules, then skip the interior of every image.
        foreach (var property in new[] { CaretIndexProperty, SelectionStartProperty, SelectionEndProperty })
        {
            var coerce = property.GetMetadata(typeof(TextBox)).CoerceValue!;
            property.OverrideMetadata<ServerEmojiTextBox>(new StyledPropertyMetadata<int>(coerce: (owner, value) =>
            {
                var editor = (ServerEmojiTextBox)owner;
                var index = coerce(owner, value);
                if (editor.Catalog is null || editor.Text is not { } text || index == 0 || index >= text.Length ||
                    !text.Contains(":server:", StringComparison.Ordinal)) return index;
                foreach (var token in ServerEmojiText.Tokens(text))
                {
                    if (index <= token.Start) break;
                    if (index >= token.End) continue;
                    return index > editor.GetValue(property) ? token.End : token.Start;
                }

                return index;
            }));
        }
    }

    public ServerEmojiTextBox()
    {
        InitializeComponent();
        InitializeEmojiSuggestions();
        CopyingToClipboard += CopySelection;
        CuttingToClipboard += CopySelection;
        // Let the channel composer handle clipboard attachments first.
        AttachedToVisualTree += (_, _) => PastingFromClipboard += PasteSelection;
        DetachedFromVisualTree += (_, _) =>
        {
            PastingFromClipboard -= PasteSelection;
            CancelPendingInput();
        };
        DataContextChanged += (_, _) => CancelPendingInput();
        TextChanging += (_, _) =>
        {
            _pendingSubmit?.TrySetResult(false);
            _pendingSubmit = null;
            // A clipped paste has invisible text that belongs only to the original edit.
            if (_pendingOverflow is not null ||
                _pendingPrefix is not null && Text?.StartsWith(_pendingPrefix, StringComparison.Ordinal) != true)
                CancelPendingInput();
        };
        GotFocus += (_, _) => Catalog?.RequestForDisplay();
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    public ServerEmojiCatalogViewModel? Catalog
    {
        get => GetValue(CatalogProperty);
        set => SetValue(CatalogProperty, value);
    }

    internal bool ReplaceRange(int start, int end, string value)
    {
        var length = Text?.Length ?? 0;
        if (IsReadOnly || !IsEffectivelyEnabled || start < 0 || end < start || end > length ||
            MaxLength > 0 && length - (end - start) + value.Length > MaxLength) return false;
        SelectionStart = start;
        SelectionEnd = end;
        if (start == end) CaretIndex = start;
        SelectedText = value;
        return true;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (e.Handled || IsReadOnly || e.Text is not { } input || !input.Contains(':'))
        {
            base.OnTextInput(e);
            return;
        }

        var text = Text ?? string.Empty;
        var start = Math.Min(SelectionStart, SelectionEnd);
        var end = Math.Max(SelectionStart, SelectionEnd);
        var room = MaxLength > 0 ? Math.Max(0, MaxLength - text.Length + end - start) : input.Length;
        // Let a pasted name shrink before enforcing the limit, but bound parsing of large clipboard data.
        if (input.Length > room) input = ServerEmojiText.LimitPaste(input, room);
        var candidate = string.Concat(text.AsSpan(0, start), input, text.AsSpan(end));
        var catalog = Catalog;
        catalog?.RequestForInput();
        if (catalog?.IsRefreshing != true && ServerEmojiText.TryExpand(candidate, start, start + input.Length, catalog, MaxLength,
                out var replaceStart, out var replacement) && ReplaceRange(replaceStart, end, replacement))
        {
            e.Handled = true;
            return;
        }

        base.OnTextInput(e);
        if (catalog is not { IsRefreshing: true } ||
            !ServerEmojiText.CompletedNames(candidate, start, start + input.Length)
                .Any(name => room > 0 || name.Open < start)) return;
        var inserted = Math.Min(room, input.Length);
        if (Text != string.Concat(text.AsSpan(0, start), input.AsSpan(0, inserted), text.AsSpan(end))) return;
        if (_loading is null)
        {
            _loading = catalog;
            _loading.PropertyChanged += OnCatalogLoaded;
            _pendingStart = start;
            SetAndRaise(IsResolvingEmojiProperty, ref _isResolvingEmoji, true);
        }
        _pendingPrefix = candidate[..(start + inserted)];
        _pendingOverflow = input.Length > inserted ? input[inserted..] : null;
    }

    internal Task<bool> WaitForEmojiAsync()
    {
        if (!IsResolvingEmoji) return Task.FromResult(true);
        if (_pendingSubmit is not null) return Task.FromResult(false);
        _pendingSubmit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _pendingSubmit.Task;
    }

    private void OnCatalogLoaded(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ServerEmojiCatalogViewModel.IsRefreshing) || _loading is not { IsRefreshing: false } catalog)
            return;
        var prefix = _pendingPrefix;
        var overflow = _pendingOverflow;
        var submit = _pendingSubmit;
        _pendingSubmit = null;
        CancelPendingInput();
        if (!ReferenceEquals(Catalog, catalog) || prefix is null || Text is not { } text ||
            !text.StartsWith(prefix, StringComparison.Ordinal))
        {
            submit?.TrySetResult(false);
            return;
        }
        var candidate = overflow is null ? text : text.Insert(prefix.Length, overflow);
        if (ServerEmojiText.TryExpand(candidate, _pendingStart, prefix.Length + (overflow?.Length ?? 0), catalog, MaxLength,
                out var start, out var replacement))
        {
            var change = replacement.Length - (prefix.Length - start);
            int Map(int index) => index <= start ? index : Math.Max(index, prefix.Length) + change;
            var caret = Map(CaretIndex);
            var anchor = Map(SelectionStart);
            var active = Map(SelectionEnd);
            if (ReplaceRange(start, prefix.Length, replacement))
            {
                CaretIndex = caret;
                SelectionStart = anchor;
                SelectionEnd = active;
            }
        }
        submit?.TrySetResult(true);
    }

    private void CancelPendingInput()
    {
        if (_loading is not null) _loading.PropertyChanged -= OnCatalogLoaded;
        _loading = null;
        _pendingPrefix = null;
        _pendingOverflow = null;
        SetAndRaise(IsResolvingEmojiProperty, ref _isResolvingEmoji, false);
        _pendingSubmit?.TrySetResult(false);
        _pendingSubmit = null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && !IsReadOnly && Catalog is not null && e.Key is Key.Back or Key.Delete && SelectionStart == SelectionEnd &&
            Text is { } text)
        {
            foreach (var token in ServerEmojiText.Tokens(text))
            {
                if (CaretIndex != (e.Key == Key.Back ? token.End : token.Start)) continue;
                SelectionStart = token.Start;
                SelectionEnd = token.End;
                break;
            }
        }

        base.OnKeyDown(e);
    }

    private void CopySelection(object? sender, RoutedEventArgs args)
    {
        if (args.Handled || Text is not { } text || !text.Contains(":server:", StringComparison.Ordinal)) return;
        var start = Math.Min(SelectionStart, SelectionEnd);
        var end = Math.Max(SelectionStart, SelectionEnd);
        var value = ServerEmojiText.ForClipboard(text, start, end, Catalog);
        if (value == text[start..end]) return;
        args.Handled = true;
        UiEvent.Observe(CopyAsync(value, args.RoutedEvent == CuttingToClipboardEvent));
    }

    private async Task CopyAsync(string value, bool cut)
    {
        var text = Text;
        var start = SelectionStart;
        var end = SelectionEnd;
        var owner = DataContext;
        try
        {
            if (await this.TryWriteClipboardTextAsync(value) && cut && !IsReadOnly &&
                ReferenceEquals(owner, DataContext) && Text == text && SelectionStart == start && SelectionEnd == end)
                SelectedText = string.Empty;
        }
        catch (Exception)
        {
            // A busy clipboard must not discard the selection.
        }
    }

    private void PasteSelection(object? sender, RoutedEventArgs args)
    {
        if (args.Handled || IsReadOnly || args is not PastingFromClipboardEventArgs { Clipboard: { } clipboard }) return;
        args.Handled = true;
        UiEvent.Observe(PasteTextAsync(clipboard));
    }

    private async Task PasteTextAsync(IClipboard clipboard)
    {
        var owner = DataContext;
        var catalog = Catalog;
        string? value;
        try { value = await clipboard.TryGetTextAsync(); }
        catch (Exception) { return; }
        if (!string.IsNullOrEmpty(value) && IsFocused && IsEffectivelyEnabled && !IsReadOnly &&
            ReferenceEquals(owner, DataContext) && ReferenceEquals(catalog, Catalog))
            RaiseEvent(new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = value });
    }
}
