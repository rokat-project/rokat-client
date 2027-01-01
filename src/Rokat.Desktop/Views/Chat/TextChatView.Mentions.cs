using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Completes plain-text mentions while keeping keyboard focus in the message composer.</summary>
public sealed partial class TextChatView
{
    private bool _mentionRefreshQueued;
    private int _mentionStart;
    private int _mentionEnd;
    private string? _mentionSourceText;
    private TextChatViewModel? _mentionOwner;
    private Guid? _mentionChannel;
    private string? _dismissedMentionText;
    private int _dismissedMentionCaret;

    private void InitializeMentionComposer()
    {
        var composer = _composerView.Editor;
        composer.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty || args.Property == TextBox.CaretIndexProperty ||
                args.Property == TextBox.SelectionStartProperty || args.Property == TextBox.SelectionEndProperty)
                QueueMentionSuggestions();
        };
        composer.GotFocus += (_, _) => ResumeMentionSuggestions();
        composer.LostFocus += (_, _) => CloseMentionSuggestions();
        _composerView.MentionSuggestionsList.AddHandler(PointerPressedEvent, OnMentionPointerPressed,
            RoutingStrategies.Tunnel, true);
    }

    private void ResumeMentionSuggestions()
    {
        _dismissedMentionText = null;
        QueueMentionSuggestions();
    }

    private void QueueMentionSuggestions()
    {
        if (_mentionRefreshQueued) return;
        _mentionRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _mentionRefreshQueued = false;
            RefreshMentionSuggestions();
        });
    }

    private void RefreshMentionSuggestions()
    {
        var composer = _composerView.Editor;
        var popup = _composerView.MentionPopupElement;
        var list = _composerView.MentionSuggestionsList;
        var text = composer.Text ?? string.Empty;
        var caret = Math.Clamp(composer.CaretIndex, 0, text.Length);
        if (text != _dismissedMentionText || caret != _dismissedMentionCaret) _dismissedMentionText = null;
        if (DataContext is not TextChatViewModel { CanCompose: true } model || !composer.IsFocused ||
            _window is not { IsActive: true } || IsReadingSuppressed || model.IsPollComposerOpen ||
            model.IsBotCommandOpen || caret == 0 ||
            composer.SelectionStart != composer.SelectionEnd ||
            (text == _dismissedMentionText && caret == _dismissedMentionCaret) ||
            !TextChatViewModel.TryGetMentionQuery(text, caret, out var start, out var query))
        {
            popup.IsOpen = false;
            return;
        }
        var suggestions = model.FindMentionSuggestions(query);
        if (suggestions.Count == 0 && query.Any(char.IsWhiteSpace))
        {
            popup.IsOpen = false;
            return;
        }
        _composerView.MentionNoResultsText.IsVisible = suggestions.Count == 0;
        list.IsVisible = suggestions.Count > 0;
        var selected = popup.IsOpen && ReferenceEquals(_mentionOwner, model) && _mentionStart == start
            ? list.SelectedItem as MentionSuggestionItem
            : null;
        list.ItemsSource = suggestions;
        list.SelectedIndex = suggestions.Count == 0 ? -1 : selected is null ? 0 : list.Items.IndexOf(selected);
        if (suggestions.Count > 0 && list.SelectedIndex < 0) list.SelectedIndex = 0;
        _mentionStart = start;
        _mentionEnd = caret;
        _mentionSourceText = text;
        _mentionOwner = model;
        _mentionChannel = model.SelectedSummary?.Id;
        popup.Width = Math.Max(180, Math.Min(360, Bounds.Width - 32));
        popup.IsOpen = true;
        if (list.SelectedItem is { } current) list.ScrollIntoView(current);
    }

    private bool HandleMentionKey(KeyEventArgs args)
    {
        if (_mentionRefreshQueued && args.Key is Key.Up or Key.Down or Key.Enter or Key.Tab or Key.Escape)
            RefreshMentionSuggestions();
        if (!_composerView.MentionPopupElement.IsOpen) return false;
        var list = _composerView.MentionSuggestionsList;
        if (args.Key == Key.Escape)
        {
            CloseMentionSuggestions();
            args.Handled = true;
            return true;
        }
        if (list.ItemCount == 0) return false;
        switch (args.Key)
        {
            case Key.Up or Key.Down when args.KeyModifiers == KeyModifiers.None:
                var direction = args.Key == Key.Up ? -1 : 1;
                list.SelectedIndex = (list.SelectedIndex + direction + list.ItemCount) % list.ItemCount;
                if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
                break;
            case Key.Enter or Key.Tab when args.KeyModifiers == KeyModifiers.None:
                InsertSelectedMention();
                break;
            default:
                return false;
        }

        args.Handled = true;
        return true;
    }

    private void OnMentionPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(null).Properties.IsLeftButtonPressed ||
            args.Source is not Control { DataContext: MentionSuggestionItem item }) return;
        _composerView.MentionSuggestionsList.SelectedItem = item;
        InsertSelectedMention();
        args.Handled = true;
    }

    private void InsertSelectedMention()
    {
        if (DataContext is not TextChatViewModel { CanCompose: true } model ||
            _composerView.MentionSuggestionsList.SelectedItem is not MentionSuggestionItem item) return;
        var composer = _composerView.Editor;
        var text = composer.Text ?? string.Empty;
        if (!_composerView.MentionPopupElement.IsOpen ||
            !ReferenceEquals(model, _mentionOwner) ||
            !model.IsCurrentMentionCompletion(_mentionSourceText, _mentionChannel, text) ||
            composer.CaretIndex != _mentionEnd || composer.SelectionStart != composer.SelectionEnd)
        {
            CloseMentionSuggestions();
            return;
        }

        if (!model.TryInsertMention(text, _mentionStart, _mentionEnd, composer.MaxLength, item, out var caret)) return;
        composer.Text = model.Draft;
        composer.SelectionStart = composer.SelectionEnd = composer.CaretIndex = caret;
        composer.Focus();
        CloseMentionSuggestions();
    }

    private void CloseMentionSuggestions()
    {
        _mentionOwner = null;
        _mentionSourceText = null;
        _mentionChannel = null;
        var composer = _composerView.Editor;
        _dismissedMentionText = composer.Text;
        _dismissedMentionCaret = composer.CaretIndex;
        _composerView.MentionPopupElement.IsOpen = false;
    }
}
