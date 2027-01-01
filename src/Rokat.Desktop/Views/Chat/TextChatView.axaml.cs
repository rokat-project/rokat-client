using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts conversation commands, file actions and popups while ChatTimeline owns message positioning and visibility.</summary>
public sealed partial class TextChatView : UserControl
{
    public static readonly DirectProperty<TextChatView, Thickness> FormattingOverlayInsetProperty =
        AvaloniaProperty.RegisterDirect<TextChatView, Thickness>(nameof(FormattingOverlayInset),
            view => view.FormattingOverlayInset);

    private Thickness _formattingOverlayInset;

    /// <summary>Reserves only the part of the timeline covered by the formatting overlay.</summary>
    public Thickness FormattingOverlayInset => _formattingOverlayInset;

    public static readonly StyledProperty<bool> IsReadingSuppressedProperty =
        AvaloniaProperty.Register<TextChatView, bool>(nameof(IsReadingSuppressed));

    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<TextChatView, bool>(nameof(IsCompact));

    public static readonly DirectProperty<TextChatView, AttachmentPreviewLayouts?> PreviewLayoutsProperty =
        AvaloniaProperty.RegisterDirect<TextChatView, AttachmentPreviewLayouts?>(
            nameof(PreviewLayouts), view => view.PreviewLayouts);

    public static readonly DirectProperty<TextChatView, TextValue?> EditKeyboardHintProperty =
        AvaloniaProperty.RegisterDirect<TextChatView, TextValue?>(nameof(EditKeyboardHint), view => view.EditKeyboardHint);

    public AttachmentPreviewLayouts? PreviewLayouts => _previewLayouts;
    public TextValue? EditKeyboardHint => _editKeyboardHint;

    /// <summary>Uses compact spacing and settings controls when the conversation occupies the media sidebar.</summary>
    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    /// <summary>Prevents covered messages from advancing read cursors or suppressing notifications.</summary>
    public bool IsReadingSuppressed
    {
        get => GetValue(IsReadingSuppressedProperty);
        set => SetValue(IsReadingSuppressedProperty, value);
    }

    private Window? _window;
    private ViewModels.Chat.TextChatViewModel? _featureModel;
    private Models.Chat.ChatMessageItem? _deleteFocusSource;
    private AttachmentPreviewLayouts? _previewLayouts;
    private TextValue? _editKeyboardHint;
    private bool _attached;
    private CancellationTokenSource? _attachmentPickerLifetime;
    private readonly Func<string, Task<bool>> _writeClipboardText;
    private Guid? _formattingChannelId;
    private readonly MessageComposerView _composerView;
    private readonly MarkdownFormattingBar _composerFormatting;
    private readonly ChatTimeline _messages;
    private readonly Grid _fileDropOverlay;
    private readonly ContentControl _botCommandPanel;
    private DispatcherTimer? _botCommandDetachTimer;
    internal TextBox ComposerEditor => _composerView.Editor;

    private void UpdateFormattingInset(Border overlay)
    {
        var overlayTop = overlay.IsVisible ? overlay.TranslatePoint(default, _messages)?.Y : null;
        var bottom = overlayTop is { } top ? Math.Clamp(_messages.Bounds.Height - top, 0, _messages.Bounds.Height) : 0;
        SetAndRaise(FormattingOverlayInsetProperty, ref _formattingOverlayInset, new Thickness(0, 0, 0, bottom));
    }

    public TextChatView()
    {
        _writeClipboardText = this.TryWriteClipboardTextAsync;
        AvaloniaXamlLoader.Load(this);
        AddHandler(ContextRequestedEvent, OnMessageContextRequested, RoutingStrategies.Tunnel);
        _fileDropOverlay = this.FindControl<Grid>("FileDropOverlay")!;
        _botCommandPanel = this.FindControl<ContentControl>("BotCommandPanel")!;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DragLeaveEvent, OnFileDragLeave, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Bubble, true);
        _messages = this.FindControl<ChatTimeline>("MessageItems")!;
        _messages.ContentChanged += QueueChatPopupValidation;
        _composerView = this.FindControl<MessageComposerView>("MessageComposer")!;
        var header = this.FindControl<Grid>("ChatHeader")!;
        var pins = this.FindControl<ContentControl>("PinsHost")!;
        // The header can grow when pins open. Keep the toolbar and some history above the input.
        void LimitEditor() => _composerView.Editor.MaxHeight = Math.Clamp(Bounds.Height - header.Bounds.Height - 148, 56, 140);
        header.SizeChanged += (_, _) => LimitEditor();
        SizeChanged += (_, args) =>
        {
            pins.MaxHeight = Math.Max(96, args.NewSize.Height * .4);
            LimitEditor();
        };
        _composerFormatting = this.FindControl<MarkdownFormattingBar>("ComposerFormatting")!;
        var formattingOverlay = this.FindControl<Border>("ComposerFormattingOverlay")!;
        LayoutUpdated += (_, _) => UpdateFormattingInset(formattingOverlay);
        formattingOverlay.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty) UpdateFormattingInset(formattingOverlay);
        };
        _composerView.Editor.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        _composerView.Editor.PastingFromClipboard += OnComposerPasting;
        InitializeMentionComposer();
        _messages.AddHandler(KeyDownEvent, OnMessageEditorKeyDown, RoutingStrategies.Tunnel);
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsReadingSuppressedProperty)
            {
                if (IsReadingSuppressed)
                {
                    _composerFormatting.DismissOverlay();
                    CloseMentionSuggestions();
                }
                ReportVisibility();
            }

            if (!(args.Property == IsCompactProperty)) return;

            Classes.Set("compact", IsCompact);
            InvalidateMeasure();
        };
        DataContextChanged += (_, _) =>
        {
            if (_featureModel is not null && !ReferenceEquals(DataContext, _featureModel))
                _composerFormatting.DismissOverlay();
            SetAndRaise(PreviewLayoutsProperty, ref _previewLayouts,
                ChatAttachmentLayouts.Get(DataContext as ViewModels.Chat.TextChatViewModel));
            _fileDropOverlay.IsVisible = false;
            if (_attached) ObserveFeatureComposer();
            CloseChatPopups();
            ReportVisibility();
        };
        AttachedToVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.Register<TextChatView, ShortcutBindingsChanged>(this,
                static (view, _) => view.RefreshEditKeyboardHint());
            RefreshEditKeyboardHint();
            _attached = true;
            ObserveFeatureComposer();
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window is not null) _window.PropertyChanged += OnWindowPropertyChanged;
            ReportVisibility();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            _attached = false;
            _fileDropOverlay.IsVisible = false;
            StopObservingFeatureComposer();
            ClearBotCommandPanel();
            CloseChatPopups();
            if (_window is not null) _window.PropertyChanged -= OnWindowPropertyChanged;
            _messages.SetReadingEnabled(false);
            _window = null;
        };
    }

    private Task<IReadOnlyList<string>> PickMessageAttachmentPathsAsync(CancellationToken cancellationToken)
    {
        if (!_attached || DataContext is not ViewModels.Chat.TextChatViewModel model ||
            !ReferenceEquals(_featureModel, model) || _window is not { } window)
            return Task.FromResult<IReadOnlyList<string>>([]);

        return window.PickAttachmentPathsAsync(cancellationToken);
    }

    private void OnFileDragOver(object? sender, DragEventArgs args)
    {
        var canDrop = DataContext is ViewModels.Chat.TextChatViewModel { CanAttachFiles: true, IsMessageDeleteConfirmationOpen: false } &&
                      args.DataTransfer.Contains(DataFormat.File);
        _fileDropOverlay.IsVisible = canDrop;
        args.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private void OnFileDragLeave(object? sender, DragEventArgs args)
    {
        _fileDropOverlay.IsVisible = false;
    }

    private void OnFileDrop(object? sender, DragEventArgs args) =>
        UiEvent.Observe(HandleFileDropAsync(args));

    private async Task HandleFileDropAsync(DragEventArgs args)
    {
        _fileDropOverlay.IsVisible = false;
        if (DataContext is not ViewModels.Chat.TextChatViewModel
            { CanAttachFiles: true, IsMessageDeleteConfirmationOpen: false, SelectedSummary: { } channel } model) return;
        args.Handled = true;
        try
        {
            var paths = args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()
                ?? throw new InvalidDataException("A resumable local source is required.")).ToArray() ?? [];
            await model.SelectAttachmentsAsync(paths, channel.Id);
        }
        catch (Exception)
        {
            model.ShowAttachmentError();
        }
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs args) =>
        UiEvent.Observe(HandleComposerKeyAsync(sender, args));

    private async Task HandleComposerKeyAsync(object? sender, KeyEventArgs args)
    {
        if (!args.Handled && sender is TextBox { IsReadOnly: false, IsEffectivelyEnabled: true } composer &&
            ShortcutBindings.Matches(ShortcutAction.PasteToComposer, args))
        {
            args.Handled = true;
            await PasteComposerAsync(composer);
            return;
        }

        if (sender is ServerEmojiTextBox emojiEditor && emojiEditor.HandleEmojiSuggestionKey(args)) return;
        if (sender is TextBox editor && MarkdownEditorActions.TryHandleKeyDown(editor,
                _composerFormatting, args)) return;
        if (HandleBotComposerKey(sender, args)) return;
        if (HandleMentionKey(args)) return;
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) &&
            DataContext is ViewModels.Chat.TextChatViewModel { IsMassMentionConfirmationVisible: true } massOwner)
        {
            massOwner.CancelMassMentionCommand.Execute(null);
            args.Handled = true;
            return;
        }
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) &&
            DataContext is ViewModels.Chat.TextChatViewModel { HasReplyTarget: true } replyOwner)
        {
            replyOwner.CancelReplyCommand.Execute(null);
            args.Handled = true;
            return;
        }

        if (!ShortcutBindings.Matches(ShortcutAction.SendMessage, args, ShortcutDefaultModifiers.WithoutShift)) return;
        args.Handled = true;
        if (DataContext is not ViewModels.Chat.TextChatViewModel viewModel || !viewModel.SendCommand.CanExecute(null)) return;
        if (sender is ServerEmojiTextBox { IsResolvingEmoji: true } pending)
        {
            var lifetime = viewModel.ComposerSelectionLifetime;
            if (!await pending.WaitForEmojiAsync() || lifetime.IsCancellationRequested || !pending.IsFocused ||
                !ReferenceEquals(DataContext, viewModel) || !viewModel.SendCommand.CanExecute(null)) return;
        }
        var wasReplying = viewModel.HasReplyTarget;
        _messages.FollowLatest();
        await viewModel.SendCommand.ExecuteAsync(null);
        // A successful send must release reply layout before the new row's first animation frame.
        if (wasReplying && !viewModel.HasReplyTarget)
            _composerView.ReplyComposerBorder.IsVisible = false;
    }

    private void OnReplyFocus(object? sender, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() => _composerView.Editor.Focus());
    }

    private void OnHistoryJumpClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(_messages.JumpToUnreadOrLatestAsync());

    private void OnMessageEditorKeyDown(object? sender, KeyEventArgs args)
    {
        var editor = args.Source as TextBox ??
                     (args.Source as Visual)?.GetVisualAncestors().OfType<TextBox>().FirstOrDefault();
        if (editor?.DataContext is not Models.Chat.ChatMessageItem { IsEditing: true } item) return;
        if (editor is ServerEmojiTextBox emojiEditor && emojiEditor.HandleEmojiSuggestionKey(args)) return;
        var formatting = (editor.Parent as Control)?.GetVisualDescendants().OfType<MarkdownFormattingBar>()
            .FirstOrDefault(bar => ReferenceEquals(bar.Editor, editor));
        if (MarkdownEditorActions.TryHandleKeyDown(editor, formatting, args)) return;
        if (ShortcutBindings.Matches(ShortcutAction.SaveOrSubmit, args, ShortcutDefaultModifiers.IncludesControl) &&
            item.SaveEditCommand.CanExecute(null))
        {
            args.Handled = true;
            if (editor is ServerEmojiTextBox { IsResolvingEmoji: true } pending)
                UiEvent.Observe(SaveAfterCompletionAsync(pending, item));
            else item.SaveEditCommand.Execute(null);
        }
    }

    private static async Task SaveAfterCompletionAsync(ServerEmojiTextBox editor, Models.Chat.ChatMessageItem item)
    {
        if (await editor.WaitForEmojiAsync() && editor.IsFocused && ReferenceEquals(editor.DataContext, item) &&
            item.IsEditing && item.SaveEditCommand.CanExecute(null)) item.SaveEditCommand.Execute(null);
    }

    private void OnMessageEditorLoaded(object? sender, RoutedEventArgs args)
    {
        QueueEditorVisibility(sender as Control, true);
    }

    private void OnEditAttachmentRemoved(object? sender, RoutedEventArgs args)
    {
        // The remove button leaves the visual tree with its attachment. Keep focus in this editor.
        if (sender is Button button && button.FindAncestorOfType<ItemsControl>()?.Parent is Control panel)
            QueueEditorVisibility(panel, true);
    }

    private void OnMessageEditorPanelKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || sender is not Control { DataContext: Models.Chat.ChatMessageItem { IsEditing: true } item } ||
            !ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) ||
            !item.CancelEditCommand.CanExecute(null)) return;
        item.CancelEditCommand.Execute(null);
        args.Handled = true;
        if (DataContext is not ViewModels.Chat.TextChatViewModel { UnsavedChanges.IsOpen: true })
            _composerView.Editor.Focus();
    }

    private void RefreshEditKeyboardHint() => SetAndRaise(EditKeyboardHintProperty, ref _editKeyboardHint,
        TextValue.Resource("MessageEditKeyboardHint",
            ShortcutBindings.GetDisplay(ShortcutAction.SaveOrSubmit),
            ShortcutBindings.GetDisplay(ShortcutAction.Dismiss)));

    private void OnMessageEditorSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        QueueEditorVisibility(sender as Control, false);
    }

    private void OnMessageEditorVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty) QueueEditorVisibility(sender as Control, true);
    }

    private void QueueEditorVisibility(Control? panel, bool takeFocus)
    {
        if (panel is not null) _messages.EnsureEditorVisible(panel, takeFocus);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == WindowBase.IsActiveProperty)
        {
            if (_window?.IsActive == true) ResumeMentionSuggestions();
            else CloseMentionSuggestions();
        }

        ReportVisibility();
    }

    private void ObserveFeatureComposer()
    {
        StopObservingFeatureComposer();
        if (!_attached) return;
        _featureModel = DataContext as ViewModels.Chat.TextChatViewModel;
        _formattingChannelId = _featureModel?.SelectedSummary?.Id;
        if (_featureModel is not null)
        {
            _attachmentPickerLifetime = new CancellationTokenSource();
            _featureModel.AttachMessageAttachmentPicker(this, PickMessageAttachmentPathsAsync,
                _attachmentPickerLifetime.Token);
            _featureModel.PropertyChanged += OnFeatureComposerChanged;
            _featureModel.SetContentLinkClipboard(_writeClipboardText);
            if (_featureModel.IsSearchOpen) QueueSearchFocus(_featureModel);
        }
        ClearBotCommandPanel();
        UpdateBotCommandPanel();
    }

    private void StopObservingFeatureComposer()
    {
        if (_featureModel is not { } model) return;
        _attachmentPickerLifetime?.Cancel();
        model.DetachMessageAttachmentPicker(this);
        _attachmentPickerLifetime?.Dispose();
        _attachmentPickerLifetime = null;
        model.PropertyChanged -= OnFeatureComposerChanged;
        _deleteFocusSource = null;
        model.CancelMessageDeleteCommand.Execute(null);
        model.ClearContentLinkClipboard(_writeClipboardText);
        _featureModel = null;
    }

    private void UpdateBotCommandPanel()
    {
        if (_featureModel is { IsBotCommandOpen: true } open)
        {
            _botCommandDetachTimer?.Stop();
            _botCommandPanel.Content = open;
            return;
        }

        if (_botCommandPanel.Content is null) return;
        _botCommandDetachTimer ??= new DispatcherTimer(UiMotion.ExitDuration, DispatcherPriority.Normal,
            (_, _) => ClearBotCommandPanel());
        _botCommandDetachTimer.Start();
    }

    private void ClearBotCommandPanel()
    {
        _botCommandDetachTimer?.Stop();
        _botCommandPanel.Content = null;
    }

    private void QueueSearchFocus(ViewModels.Chat.TextChatViewModel owner)
    {
        var isOpen = owner.IsSearchOpen;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_featureModel, owner) || owner.IsSearchOpen != isOpen || !IsEffectivelyVisible) return;
            if (isOpen)
                this.GetVisualDescendants().OfType<MessageSearchView>()
                    .FirstOrDefault(view => view.IsEffectivelyVisible && ReferenceEquals(view.DataContext, owner.SearchPanel))
                    ?.FocusInput();
            else
                this.FindControl<Button>("SearchButton")?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnMessageDeleteKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) ||
            _featureModel is not { IsMessageDeleteConfirmationOpen: true } owner) return;
        args.Handled = true;
        owner.CancelMessageDeleteCommand.Execute(null);
    }

    private void QueueMessageDeleteFocus(ViewModels.Chat.TextChatViewModel owner)
    {
        var source = _deleteFocusSource;
        var opening = owner.IsMessageDeleteConfirmationOpen;
        _deleteFocusSource = owner.MessageToDelete;
        if (opening) CloseMentionSuggestions();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_featureModel, owner) || owner.IsMessageDeleteConfirmationOpen != opening ||
                !IsEffectivelyVisible) return;
            if (opening)
            {
                this.FindControl<Button>("CancelMessageDeleteButton")?.Focus(NavigationMethod.Tab);
                return;
            }

            if (source is null || source.Message.ChannelId != owner.SelectedSummary?.Id) return;
            if (!source.IsBusy && !source.IsDeleted && _messages.ContainerFromItem(source) is { } row)
            {
                Control? target = source.IsEditing
                    ? row.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(input => input.IsEffectivelyVisible)
                    : row.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Classes.Contains("messageActions"));
                if (target?.Focus(NavigationMethod.Tab) == true) return;
            }

            if (!_composerView.Editor.Focus()) this.FindControl<Button>("SearchButton")?.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void OnFeatureComposerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ViewModels.Chat.TextChatViewModel.IsMessageDeleteConfirmationOpen) when _featureModel is { } deleteOwner:
                ReportVisibility();
                QueueMessageDeleteFocus(deleteOwner);
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.IsSearchOpen) when _featureModel is { } owner:
                QueueSearchFocus(owner);
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.SelectedSummary):
                _fileDropOverlay.IsVisible = false;
                var id = _featureModel?.SelectedSummary?.Id;
                if (id != _formattingChannelId)
                {
                    _composerFormatting.DismissOverlay();
                    CloseMentionSuggestions();
                }
                _formattingChannelId = id;
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.CanAttachFiles):
                _fileDropOverlay.IsVisible = false;
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.IsPollComposerOpen):
                {
                    ReportVisibility();
                    if (_featureModel is { IsPollComposerOpen: true } pollOwner)
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!ReferenceEquals(_featureModel, pollOwner) || !pollOwner.IsPollComposerOpen) return;
                            this.GetVisualDescendants().OfType<ChatFeatureComposerView>().FirstOrDefault()
                                ?.FindControl<TextBox>("PollQuestionInput")?.Focus();
                        });
                    else
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (ReferenceEquals(_featureModel, sender) && _featureModel?.IsPollComposerOpen == false)
                                _composerView.Editor.Focus();
                        });
                    break;
                }
            case nameof(ViewModels.Chat.TextChatViewModel.IsBotCommandOpen):
                UpdateBotCommandPanel();
                break;
        }
        switch (args.PropertyName)
        {
            case nameof(ViewModels.Chat.TextChatViewModel.IsBotCommandOpen) when _featureModel?.IsBotCommandOpen == true:
                Dispatcher.UIThread.Post(() =>
                {
                    if (_featureModel?.IsBotCommandOpen != true) return;
                    var composer = _composerView.Editor;
                    if (composer is null) return;
                    composer.Focus();
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                });
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.MemberDirectory):
                QueueMentionSuggestions();
                break;
        }
        // Refreshing forum metadata also raises CanCompose while typing in the same topic.
        if (args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.IsPollComposerOpen) ||
            args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.CanCompose) && _featureModel?.CanCompose != true)
            CloseMentionSuggestions();
    }

    private void ReportVisibility()
    {
        var covered = DataContext is ViewModels.Chat.TextChatViewModel model &&
                      (model.IsPollComposerOpen || model.IsMessageDeleteConfirmationOpen);
        _messages.SetReadingEnabled(!IsReadingSuppressed && _imageViewer is null && !covered);
    }
}
