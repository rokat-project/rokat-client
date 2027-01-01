using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Presents the shared workspace for personal conversations.</summary>
public sealed partial class DirectMessagesView : UserControl
{
    private readonly DispatcherTimer _securityCardTimer = new();
    private DirectMessagesViewModel? _historyOwner;
    private DirectConversationOverview? _securityCardConversation;
    private TopLevel? _securityCardTopLevel;
    private bool _securityKeyboardFocus;
    private DirectConversationKey? _openedTimeline;
    private (DirectConversationKey Key, Vector Offset)? _compactHistoryPosition;
    private DirectConversationKey? _conversationReturnKey;
    private DirectConversationKey? _focusedConversationBeforeRefresh;
    private bool _conversationListVisible = true;
    private int _conversationFocusVersion;
    private bool _showLatestQueued;
    private CancellationTokenSource? _viewLifetime;
    private (Flyout Flyout, DirectConversationKey Conversation)? _composerEmoji;
    private (DirectConversationKey Key, Control? Focus)? _fullscreenCall;

    public static readonly DirectProperty<DirectMessagesView, Thickness> FormattingOverlayInsetProperty =
        AvaloniaProperty.RegisterDirect<DirectMessagesView, Thickness>(nameof(FormattingOverlayInset),
            view => view.FormattingOverlayInset);

    private Thickness _formattingOverlayInset;

    /// <summary>Reserves the portion of the history viewport covered by formatting.</summary>
    public Thickness FormattingOverlayInset => _formattingOverlayInset;

    private void UpdateFormattingInset(Border overlay)
    {
        var available = Math.Max(0, Timeline.Bounds.Height - CallPreview.Margin.Top - CallPreview.Margin.Bottom);
        var formatting = overlay.IsVisible ? overlay.Bounds.Height + overlay.Margin.Bottom : 0;
        var shared = Math.Max(0, available - formatting);
        CallPreview.Height = _historyOwner switch
        {
            { IsInlineCallFullscreen: true } => available,
            { IsInlineCallExpanded: true } => shared * .70,
            _ => Math.Min(shared * .42, 320)
        };
        var top = overlay.IsVisible ? overlay.TranslatePoint(default, HistoryViewport)?.Y : null;
        var bottom = top is { } y ? Math.Clamp(HistoryViewport.Bounds.Height - y, 0, HistoryViewport.Bounds.Height) : 0;
        SetAndRaise(FormattingOverlayInsetProperty, ref _formattingOverlayInset, new Thickness(0, 0, 0, bottom));
    }

    public DirectMessagesView()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) => UpdateFormattingInset(FormattingOverlay);
        FormattingOverlay.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty) UpdateFormattingInset(FormattingOverlay);
        };
        _tail = new ChatTail(History, QueueFollowLatest);
        ChatScrollInput.Attach(History, BeginHistoryScroll, FinishHistoryScroll, ScrollToLatest);
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        AttachFileDrop();
        History.AddHandler(ContextRequestedEvent, OnMessageContextRequested, RoutingStrategies.Tunnel);
        ConversationList.AddHandler(KeyDownEvent, OnConversationListKeyDown, RoutingStrategies.Tunnel);
        SecurityCard.AddHandler(KeyDownEvent, OnSecurityCardKeyDown, RoutingStrategies.Tunnel);
        SecurityIndicator.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsEffectivelyEnabledProperty && !SecurityIndicator.IsEffectivelyEnabled) CloseSecurityCard();
        };
        _securityCardTimer.Tick += OnSecurityCardTimerTick;
        ApplyWorkspaceWidth();
        this.ObserveAttachedDataContext<DirectMessagesViewModel>(ObserveHistory);
    }

    private void OnWorkspaceSizeChanged(object? sender, SizeChangedEventArgs args) => ApplyWorkspaceWidth();

    private void OnHistorySizeChanged(object? sender, SizeChangedEventArgs args)
    {
        ObserveViewport(History.Scroll as ScrollViewer);
        ShowLatestWhenOpening();
        RestoreCompactHistoryPosition();
    }

    private void OnTimelineSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        FormattingPreviewScroll.MaxHeight = Math.Clamp(args.NewSize.Height * .25, 32, 180);
        SearchPanel.Width = Math.Min(320, args.NewSize.Width);
        Grid.SetColumnSpan(HistoryViewport, args.NewSize.Width < 740 ? 2 : 1);
    }

    private void ApplyWorkspaceWidth()
    {
        var workspace = Workspace;
        if (workspace is null || workspace.ColumnDefinitions.Count < 2 || workspace.Bounds.Width <= 0) return;

        var compact = workspace.Bounds.Width < 650;
        workspace.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : 260);
        Grid.SetColumn(ConversationSidebar, compact ? 1 : 0);
        if (_historyOwner is { } owner) owner.IsCompact = compact;
    }

    private void ObserveHistory(DirectMessagesViewModel? owner)
    {
        if (ReferenceEquals(_historyOwner, owner)) return;
        if (_historyOwner is not null) Formatting.DismissOverlay();
        ResetHistoryPosition();
        CloseSecurityCard();
        CloseComposerEmojiPicker();
        FileDropOverlay.IsVisible = false;
        _securityKeyboardFocus = false;
        if (_historyOwner is not null)
        {
            _historyOwner.PropertyChanging -= OnHistoryOwnerChanging;
            _historyOwner.PropertyChanged -= OnHistoryOwnerChanged;
            _historyOwner.MessageSubmitted -= OnMessageSubmitted;
            _historyOwner.DetachFilePicker(this);
        }
        _viewLifetime?.Cancel();
        _viewLifetime?.Dispose();
        _viewLifetime = null;
        ObserveViewport(owner is null ? null : History.Scroll as ScrollViewer);
        _historyOwner = owner;
        _fullscreenCall = null;
        _focusEditorOnLoad = false;
        _compactHistoryPosition = null;
        _conversationReturnKey = null;
        _focusedConversationBeforeRefresh = null;
        ++_conversationFocusVersion;
        _conversationListVisible = owner?.ShowConversationList ?? true;
        if (owner is null) return;
        owner.PropertyChanging += OnHistoryOwnerChanging;
        owner.PropertyChanged += OnHistoryOwnerChanged;
        owner.MessageSubmitted += OnMessageSubmitted;
        ApplyWorkspaceWidth();
        _viewLifetime = new CancellationTokenSource();
        owner.AttachFilePicker(this, PickOfferFilePathsAsync, PickSaveDirectoryAsync, _viewLifetime.Token);
        ShowLatestWhenOpening();
    }

    private void OnHistoryOwnerChanging(object? sender, PropertyChangingEventArgs args)
    {
        if (args.PropertyName == nameof(DirectMessagesViewModel.Messages)) PreserveHistoryPosition();
        if (args.PropertyName != nameof(DirectMessagesViewModel.VisibleConversations)) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() as Control;
        if (focused is ListBoxItem { DataContext: DirectConversationRow row } && ConversationList.IsKeyboardFocusWithin)
            _focusedConversationBeforeRefresh = row.Key;
    }

    private void OnHistoryOwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(DirectMessagesViewModel.IsInlineCallExpanded)
            or nameof(DirectMessagesViewModel.IsInlineCallFullscreen))
        {
            UpdateFormattingInset(FormattingOverlay);
        }
        if (args.PropertyName == nameof(DirectMessagesViewModel.IsInlineCallFullscreen))
        {
            if (_historyOwner is { IsInlineCallFullscreen: true, Selected: { } selected } owner)
            {
                if (_fullscreenCall is not null) return;
                Formatting.DismissOverlay();
                _fullscreenCall = (selected.Key, TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_historyOwner == owner && owner.IsInlineCallFullscreen) CallPreview.Focus();
                });
            }
            else if (_fullscreenCall is { } previous)
            {
                _fullscreenCall = null;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_historyOwner?.IsViewingConversation(previous.Key) != true ||
                        !HistoryViewport.IsEffectivelyVisible || !HistoryViewport.IsEffectivelyEnabled ||
                        TopLevel.GetTopLevel(this) is not Window { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized })
                        return;
                    _historyOwner.MarkSelectedConversationRead();
                    if (previous.Focus is { IsEffectivelyVisible: true } control) control.Focus();
                });
            }
        }
        switch (args.PropertyName)
        {
            case nameof(DirectMessagesViewModel.VisibleConversations) when _focusedConversationBeforeRefresh is { } focused:
                _focusedConversationBeforeRefresh = null;
                RestoreConversationFocus(focused);
                break;
        }
        if (_securityCardConversation is { } shown && !IsCurrentSecurityConversation(shown))
            CloseSecurityCard(restoreFocus: true);
        if (_composerEmoji is { } emoji && !CanInsertComposerEmoji(_historyOwner, emoji.Conversation))
            CloseComposerEmojiPicker();
        switch (args.PropertyName)
        {
            case nameof(DirectMessagesViewModel.IsEditing) when ReferenceEquals(sender, _historyOwner) &&
                                                               _historyOwner is { } editorOwner:
                _focusEditorOnLoad = editorOwner.IsEditing;
                if (!_focusEditorOnLoad) FocusComposerAfterLayout();
                break;
            case nameof(DirectMessagesViewModel.IsSearchOpen):
                if (_historyOwner?.IsSearchOpen == false && SearchPanel.IsKeyboardFocusWithin) FocusSearchButton();
                ShowLatestWhenOpening();
                break;
            case nameof(DirectMessagesViewModel.IsReplying) when ReferenceEquals(sender, _historyOwner) &&
                                                                _historyOwner?.IsReplying == true:
                FocusComposerAfterLayout();
                break;
            case nameof(DirectMessagesViewModel.Selected):
                Formatting.DismissOverlay();
                FileDropOverlay.IsVisible = false;
                var key = _historyOwner?.Selected?.Key;
                if (_openedTimeline != key) ResetHistoryPosition();
                if (_compactHistoryPosition?.Key != key) _compactHistoryPosition = null;
                ShowLatestWhenOpening();
                break;
            case nameof(DirectMessagesViewModel.OpeningUnread):
                ResetHistoryPosition();
                _compactHistoryPosition = null;
                ShowLatestWhenOpening();
                break;
            case nameof(DirectMessagesViewModel.ShowConversationList):
                UpdateConversationListPosition();
                break;
            case nameof(DirectMessagesViewModel.Messages):
                OnHistoryUpdated();
                ShowLatestWhenOpening();
                break;
            case nameof(DirectMessagesViewModel.ShowConversationPane) when _historyOwner?.ShowConversationPane == true:
                ShowLatestWhenOpening();
                RestoreCompactHistoryPosition();
                break;
        }
    }

    private void OnConversationListKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || args.Source is not (ListBox or ListBoxItem) || _historyOwner is not { } owner) return;
        var conversation = (args.Source as ListBoxItem)?.DataContext as DirectConversationRow ??
                           ConversationList.SelectedItem as DirectConversationRow;
        if (conversation is null) return;
        if (ShortcutBindings.Matches(ShortcutAction.DeleteConversation, args))
        {
            owner.RequestDeleteConversationCommand.Execute(conversation.Overview);
            args.Handled = true;
            return;
        }
        if (args.KeyModifiers != KeyModifiers.None || args.Key is not (Key.Enter or Key.Space)) return;
        owner.OpenListedConversationCommand.Execute(conversation);
        if (owner.IsCompact)
            Dispatcher.UIThread.Post(() =>
            {
                if (BackToConversations.IsEffectivelyVisible) BackToConversations.Focus(NavigationMethod.Tab);
            }, DispatcherPriority.Loaded);
        args.Handled = true;
    }

    private void OnConversationListTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is not Visual source || _historyOwner is not { } owner ||
            source.GetSelfAndVisualAncestors().FirstOrDefault(control => control is ListBoxItem or Button)
                is not ListBoxItem { DataContext: DirectConversationRow conversation }) return;
        owner.OpenListedConversationCommand.Execute(conversation);
        args.Handled = true;
    }

    private void OnBackToConversationsClick(object? sender, RoutedEventArgs args)
    {
        if (_historyOwner is not { Selected: { } selected } owner) return;
        if (History.Scroll is ScrollViewer scroll) _compactHistoryPosition = (selected.Key, scroll.Offset);
        owner.BackToConversations();
    }

    private void UpdateConversationListPosition()
    {
        if (_historyOwner is not { } owner || _conversationListVisible == owner.ShowConversationList) return;
        _conversationListVisible = owner.ShowConversationList;
        if (!_conversationListVisible)
        {
            _conversationReturnKey = owner.IsCompact ? owner.Selected?.Key : null;
            return;
        }

        if (_conversationReturnKey is not { } key) return;
        _conversationReturnKey = null;
        RestoreConversationFocus(key, returning: true);
    }

    private void RestoreConversationFocus(DirectConversationKey key, bool returning = false)
    {
        var owner = _historyOwner;
        var version = ++_conversationFocusVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _conversationFocusVersion || owner is null || !ReferenceEquals(_historyOwner, owner) ||
                !owner.ShowConversationList || !ConversationSearch.IsEffectivelyVisible) return;
            var focused = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement();
            if (!returning && focused is Control { IsEffectivelyVisible: true } && !ConversationList.IsKeyboardFocusWithin &&
                !ReferenceEquals(focused, this)) return;

            var item = owner.VisibleConversations.FirstOrDefault(row => row.Key == key);
            if (item is not null && ConversationList.IsEffectivelyVisible)
            {
                ConversationList.ScrollIntoView(item);
                if (ConversationList.ContainerFromItem(item) is ListBoxItem row && row.Focus(NavigationMethod.Tab))
                    return;
            }
            ConversationSearch.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void OnRetryConversationsClick(object? sender, RoutedEventArgs args) =>
        ConversationSearch.Focus(NavigationMethod.Tab);

    private void OnClearConversationFilterClick(object? sender, RoutedEventArgs args) => ClearConversationFilter();

    private void ClearConversationFilter()
    {
        if (_historyOwner is { } owner) owner.ConversationFilter = string.Empty;
        ConversationSearch.Focus(NavigationMethod.Tab);
    }

    private void RestoreCompactHistoryPosition()
    {
        if (_compactHistoryPosition is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_compactHistoryPosition is not { } saved || _historyOwner?.Selected?.Key != saved.Key ||
                !History.IsEffectivelyVisible || History.Bounds.Height <= 0 || History.Scroll is not ScrollViewer scroll)
                return;
            _compactHistoryPosition = null;
            scroll.Offset = saved.Offset;
        }, DispatcherPriority.Loaded);
    }

    private void OnSecurityPointerEntered(object? sender, PointerEventArgs args)
    {
        _securityCardTimer.Stop();
        if (SecurityPopup.IsOpen) return;
        _securityCardTimer.Interval = TimeSpan.FromMilliseconds(180);
        _securityCardTimer.Start();
    }

    private void OnSecurityPointerExited(object? sender, PointerEventArgs args) => ScheduleSecurityCardClose();

    private void OnSecurityPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (args.Pointer.Type != PointerType.Touch ||
            !new Rect(SecurityIndicator.Bounds.Size).Contains(args.GetPosition(SecurityIndicator))) return;
        if (SecurityPopup.IsOpen) CloseSecurityCard(restoreFocus: true);
        else OpenSecurityCard();
        args.Handled = true;
    }

    private void OnSecurityGotFocus(object? sender, FocusChangedEventArgs args)
    {
        if (args.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;
        _securityKeyboardFocus = true;
        _securityCardTimer.Stop();
        OpenSecurityCard();
    }

    private void OnSecurityLostFocus(object? sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, SecurityIndicator)) _securityKeyboardFocus = false;
        ScheduleSecurityCardClose();
    }

    private void ScheduleSecurityCardClose()
    {
        _securityCardTimer.Stop();
        if (!SecurityPopup.IsOpen) return;
        _securityCardTimer.Interval = TimeSpan.FromMilliseconds(250);
        _securityCardTimer.Start();
    }

    private void OnSecurityCardTimerTick(object? sender, EventArgs args)
    {
        _securityCardTimer.Stop();
        if (!SecurityPopup.IsOpen)
        {
            if (SecurityIndicator.IsPointerOver) OpenSecurityCard();
            return;
        }
        if (!SecurityIndicator.IsPointerOver && !SecurityCard.IsPointerOver && !SecurityCard.IsKeyboardFocusWithin &&
            !(_securityKeyboardFocus && SecurityIndicator.IsFocused)) CloseSecurityCard();
    }

    private void OpenSecurityCard()
    {
        if (SecurityPopup.IsOpen || _historyOwner?.Selected is not { } selected || !IsCurrentSecurityConversation(selected)) return;
        _securityCardConversation = selected;
        SecurityPopup.IsOpen = true;
    }

    private void OnSecurityPopupOpened(object? sender, EventArgs args)
    {
        _securityCardTopLevel = TopLevel.GetTopLevel(SecurityIndicator);
        if (_securityCardTopLevel is not { } host) return;
        host.AddHandler(KeyDownEvent, OnSecurityCardEscape, RoutingStrategies.Tunnel);
        host.AddHandler(PointerPressedEvent, OnSecurityCardOutsidePointerPressed, RoutingStrategies.Tunnel);
        host.LayoutUpdated += OnSecurityCardLayoutUpdated;
        if (host is Window window) window.Deactivated += OnSecurityWindowDeactivated;
    }

    private void OnSecurityPopupClosed(object? sender, EventArgs args)
    {
        _securityCardTimer.Stop();
        _securityCardConversation = null;
        if (_securityCardTopLevel is not { } host) return;
        _securityCardTopLevel = null;
        host.RemoveHandler(KeyDownEvent, OnSecurityCardEscape);
        host.RemoveHandler(PointerPressedEvent, OnSecurityCardOutsidePointerPressed);
        host.LayoutUpdated -= OnSecurityCardLayoutUpdated;
        if (host is Window window) window.Deactivated -= OnSecurityWindowDeactivated;
    }

    private void OnSecurityWindowDeactivated(object? sender, EventArgs args) => CloseSecurityCard(restoreFocus: true);

    private void OnSecurityCardLayoutUpdated(object? sender, EventArgs args)
    {
        if (!SecurityIndicator.IsEffectivelyVisible) CloseSecurityCard();
    }

    private void OnSecurityCardOutsidePointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.Source is Visual source && !source.GetSelfAndVisualAncestors().Any(visual =>
                ReferenceEquals(visual, SecurityIndicator) || ReferenceEquals(visual, SecurityCard)))
            CloseSecurityCard();
    }

    private bool IsCurrentSecurityConversation(DirectConversationOverview shown) =>
        SecurityIndicator is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } &&
        _historyOwner?.IsCurrentVerification(shown) == true;

    private void CloseSecurityCard(bool restoreFocus = false)
    {
        _securityCardTimer.Stop();
        var focusIndicator = restoreFocus && SecurityCard.IsKeyboardFocusWithin &&
                             SecurityIndicator is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true };
        _securityCardConversation = null;
        SecurityPopup.IsOpen = false;
        if (focusIndicator) SecurityIndicator.Focus();
    }

    private void OnSecurityConfirmClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(ConfirmSecurityAsync());

    private async Task ConfirmSecurityAsync()
    {
        if (_securityCardConversation is not { } shown || _historyOwner is not { CanVerifySelected: true } owner ||
            !IsCurrentSecurityConversation(shown) || !owner.VerifyCommand.CanExecute(shown)) return;
        CloseSecurityCard(restoreFocus: true);
        await owner.VerifyCommand.ExecuteAsync(shown);
    }

    private void OnSecurityCardKeyDown(object? sender, KeyEventArgs args)
    {
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
        {
            OnSecurityCardEscape(sender, args);
            return;
        }

        switch (args)
        {
            case { Key: Key.Tab, KeyModifiers: KeyModifiers.Shift }:
                args.Handled = SecurityIndicator.Focus(NavigationMethod.Tab);
                break;
            case { Key: Key.Tab, KeyModifiers: KeyModifiers.None }:
                CloseSecurityCard();
                args.Handled = TopLevel.GetTopLevel(SecurityIndicator)?.FocusManager.TryMoveFocus(NavigationDirection.Next,
                    new FindNextElementOptions { FocusedElement = SecurityIndicator }) == true;
                break;
        }
    }

    private void OnSecurityCardEscape(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) ||
            !SecurityPopup.IsOpen) return;
        CloseSecurityCard(restoreFocus: true);
        args.Handled = true;
    }

    private void OnSearchClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not DirectMessagesViewModel { Selected: not null } model) return;
        if (model.IsSearchOpen) FocusSearchButton();
        else FocusSearch();
    }

    private void OnSearchResultSelected(object? sender, DirectMessageSearchSelectedEventArgs args) =>
        LocateMessage(args.MessageId);

    private void OnCancelReplyClick(object? sender, RoutedEventArgs args) => FocusComposerAfterLayout();

    private void OnLocateReply(object? sender, RoutedEventArgs args)
    {
        if (sender is Control { DataContext: DirectMessageRow { CanLocateReply: true, ReplyTo: { } id } })
            LocateMessage(id);
    }

    private void LocateMessage(Guid id)
    {
        if (_historyOwner is not { Selected: { } selection } model) return;
        model.CloseSearchCommand.Execute(null);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_historyOwner, model) || model.Selected?.Key != selection.Key ||
                model.Messages.FirstOrDefault(row => row.Id == id) is not { } target) return;
            ShowHistoryRow(target);
            target.IsLocated = true;
            DispatcherTimer.RunOnce(() => target.IsLocated = false, TimeSpan.FromSeconds(1.5));
        }, DispatcherPriority.Loaded);
    }

    private void ShowLatestWhenOpening()
    {
        if (_showLatestQueued || _historyOwner?.Selected?.Key == _openedTimeline) return;
        _showLatestQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _showLatestQueued = false;
            if (_historyOwner is not { Selected: { } selection, IsSearchOpen: false, Messages.Count: > 0 } model ||
                selection.Key == _openedTimeline ||
                History is not { IsEffectivelyVisible: true, Bounds.Height: > 0 })
                return;

            _openedTimeline = selection.Key;
            if (model.OpeningUnread is { } unread) ShowHistoryRow(unread);
            else ScrollToLatest();
        }, DispatcherPriority.Loaded);
    }

    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || DataContext is not DirectMessagesViewModel model) return;
        if (args.Source is Visual visual &&
            visual.GetSelfAndVisualAncestors().OfType<ServerEmojiTextBox>().FirstOrDefault() is { } emojiEditor &&
            emojiEditor.HandleEmojiSuggestionKey(args)) return;
        if (args is { Key: Key.Escape, KeyModifiers: KeyModifiers.None })
        {
            if (model.IsInlineCallFullscreen && model.CallVideo is { } video)
            {
                video.ToggleViewerFullscreenCommand.Execute(null);
                args.Handled = true;
                return;
            }
            if (model.HasConversationFilter && ConversationSearch.IsKeyboardFocusWithin)
            {
                ClearConversationFilter();
                args.Handled = true;
                return;
            }
        }
        if (SecurityPopup.IsOpen && args is { Key: Key.Tab, KeyModifiers: KeyModifiers.None } &&
            SecurityIndicator.IsFocused && SecurityConfirmButton is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } &&
            SecurityConfirmButton.Focus(NavigationMethod.Tab))
        {
            args.Handled = true;
            return;
        }
        if (model.IsDeleteConfirmationVisible)
        {
            if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
            model.CancelDeleteConfirmationCommand.Execute(null);
            args.Handled = true;
            return;
        }

        if (!model.ShowConversationPane || model.Selected is null) return;
        if (TryHandleSearchShortcut(args) || args.Handled) return;
        if (model.IsSearchOpen && ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                     ShortcutDefaultModifiers.Any))
        {
            model.CloseSearchCommand.Execute(null);
            FocusSearchButton();
            args.Handled = true;
        }
        else if (model.IsEditing && args.Source is Control source &&
                 source.GetSelfAndVisualAncestors().OfType<StackPanel>()
                     .FirstOrDefault(candidate => candidate.Classes.Contains("directEditor")) is { } panel)
        {
            if (source is TextBox editor && MarkdownEditorActions.TryHandleKeyDown(editor,
                    panel.GetVisualDescendants().OfType<MarkdownFormattingBar>()
                        .FirstOrDefault(bar => ReferenceEquals(bar.Editor, editor)), args)) return;
            if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
            {
                args.Handled = true;
                if (!model.IsBusy) model.CancelEditCommand.Execute(null);
            }
            else if (ShortcutBindings.Matches(ShortcutAction.SaveOrSubmit, args))
            {
                args.Handled = true;
                if (model.CanSaveEdit) model.SaveEditCommand.Execute(null);
            }
        }
        else if (Compose?.IsKeyboardFocusWithin == true)
        {
            UiEvent.Observe(HandleComposeKeyAsync(model, args));
        }
    }

    internal bool TryHandleSearchShortcut(KeyEventArgs args)
    {
        if (DataContext is not DirectMessagesViewModel
            { ShowConversationPane: true, Selected: not null, IsDeleteConfirmationVisible: false } model ||
            !ShortcutBindings.Matches(ShortcutAction.SearchConversation, args)) return false;
        model.OpenSearchCommand.Execute(null);
        FocusSearch();
        args.Handled = true;
        return true;
    }

    private async Task HandleComposeKeyAsync(DirectMessagesViewModel model, KeyEventArgs args)
    {
        if (ShortcutBindings.Matches(ShortcutAction.PasteToComposer, args) && Compose.IsEffectivelyEnabled && !Compose.IsReadOnly)
        {
            args.Handled = true;
            await PasteComposerAsync(model);
            return;
        }

        if (MarkdownEditorActions.TryHandleKeyDown(Compose, Formatting, args)) return;
        if (model.IsReplying && ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
        {
            model.CancelReplyCommand.Execute(null);
            args.Handled = true;
            return;
        }

        if (!ShortcutBindings.Matches(ShortcutAction.SendMessage, args)) return;
        args.Handled = true;
        if (model.CanSubmit && model.SubmitCommand.CanExecute(null)) await model.SubmitCommand.ExecuteAsync(null);
    }

    private void FocusComposerAfterLayout()
    {
        var owner = _historyOwner;
        var conversation = owner?.Selected?.Key;
        Dispatcher.UIThread.Post(() =>
        {
            if (this.IsAttachedToVisualTree() && ReferenceEquals(_historyOwner, owner) &&
                owner?.Selected?.Key == conversation) FocusComposer();
        }, DispatcherPriority.Loaded);
    }

    private void FocusComposer() =>
        Compose?.Focus(NavigationMethod.Pointer);

    private void FocusSearch()
    {
        Dispatcher.UIThread.Post(() => SearchPanel.FocusInput());
    }

    private void FocusSearchButton()
    {
        Dispatcher.UIThread.Post(() => SearchButton?.Focus(NavigationMethod.Pointer));
    }

    private void OnShowComposerEmojiPicker(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control anchor || TopLevel.GetTopLevel(anchor) is not { } topLevel ||
            _historyOwner is not { Selected: { } selection } owner ||
            !CanInsertComposerEmoji(owner, selection.Key)) return;

        Formatting.DismissOverlay();
        CloseComposerEmojiPicker();
        var picker = new EmojiPickerViewModel();
        var flyout = EmojiPickerView.CreateFlyout(picker, topLevel);
        flyout.Placement = PlacementMode.TopEdgeAlignedRight;
        UiPopupMotion.Attach(flyout);
        if (flyout.Popup is { } popup) popup.ShouldUseOverlayLayer = true;
        var returnToComposer = false;

        picker.EmojiSelected += emoji =>
        {
            if (_composerEmoji?.Flyout != flyout || !CanInsertComposerEmoji(owner, selection.Key)) return;
            returnToComposer = true;
            InsertComposerEmoji(emoji);
            flyout.Hide();
        };
        flyout.Closed += (_, _) =>
        {
            topLevel.RemoveHandler(KeyDownEvent, DismissPicker);
            if (_composerEmoji?.Flyout == flyout) _composerEmoji = null;
            picker.Dispose();
            if (returnToComposer && CanInsertComposerEmoji(owner, selection.Key)) FocusComposerAfterLayout();
        };
        _composerEmoji = (flyout, selection.Key);
        topLevel.AddHandler(KeyDownEvent, DismissPicker, RoutingStrategies.Tunnel, handledEventsToo: true);
        flyout.ShowAt(anchor);
        return;

        void DismissPicker(object? _, KeyEventArgs keyArgs)
        {
            if (_composerEmoji?.Flyout != flyout || !ShortcutBindings.Matches(ShortcutAction.Dismiss, keyArgs,
                    ShortcutDefaultModifiers.Any)) return;
            keyArgs.Handled = true;
            returnToComposer = true;
            flyout.Hide();
        }
    }

    private bool CanInsertComposerEmoji(DirectMessagesViewModel? owner, DirectConversationKey conversation) =>
        ReferenceEquals(_historyOwner, owner) && owner is { CanCompose: true } &&
        owner.IsViewingConversation(conversation) && Compose.IsEffectivelyVisible;

    private void InsertComposerEmoji(string emoji)
    {
        var length = Compose.Text?.Length ?? 0;
        var start = Math.Clamp(Math.Min(Compose.SelectionStart, Compose.SelectionEnd), 0, length);
        var end = Math.Clamp(Math.Max(Compose.SelectionStart, Compose.SelectionEnd), start, length);
        if (length - (end - start) + emoji.Length > Compose.MaxLength) return;

        Compose.SelectedText = emoji;
        Compose.CaretIndex = Compose.SelectionStart = Compose.SelectionEnd = start + emoji.Length;
    }

    private void CloseComposerEmojiPicker()
    {
        if (_composerEmoji is not { } emoji) return;
        _composerEmoji = null;
        UiPopupMotion.HideImmediately(emoji.Flyout);
    }

    private void OnReact(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: DirectMessageRow row } anchor ||
            DataContext is not DirectMessagesViewModel model ||
            _viewLifetime is not { } viewLifetime ||
            model.CreateReactionPicker(row.Id, viewLifetime.Token) is not { } reaction) return;
        var (picker, applyReaction) = reaction;
        var flyout = EmojiPickerView.CreateFlyout(picker, TopLevel.GetTopLevel(this));
        picker.EmojiSelected += emoji =>
        {
            flyout.Hide();
            applyReaction(emoji);
        };
        flyout.Closed += (_, _) => picker.Dispose();
        if (anchor is MenuItem)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(model, _historyOwner) && model.Messages.Contains(row) &&
                    History.ContainerFromItem(row) is { IsEffectivelyVisible: true } container)
                    flyout.ShowAt(container);
                else picker.Dispose();
            });
        }
        else flyout.ShowAt(anchor);
    }

    private Task<string[]> PickOfferFilePathsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return this.IsAttachedToVisualTree() && TopLevel.GetTopLevel(this) is { } top
            ? top.PickDirectMessageOfferPathsAsync(cancellationToken)
            : Task.FromResult(Array.Empty<string>());
    }

    private Task<string?> PickSaveDirectoryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return this.IsAttachedToVisualTree() && TopLevel.GetTopLevel(this) is { } top
            ? top.PickDirectMessageSaveDirectoryAsync(cancellationToken)
            : Task.FromResult<string?>(null);
    }
}
