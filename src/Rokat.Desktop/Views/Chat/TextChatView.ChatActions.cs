using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Views.Files;
using Rokat.Platform.Windows.Files;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts scoped emoji selection, attachment downloads and the modal image overlay without changing the chat viewport.</summary>
public sealed partial class TextChatView
{
    private bool _popupValidationQueued;

    private static void OnMessageContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (args.Source is not Control source) return;
        // Let nested editors and Markdown keep their own copy menu; suppress only the empty history menu.
        var owner = source.GetVisualAncestors().OfType<Control>().Prepend(source)
            .FirstOrDefault(control => control.ContextMenu is not null || control.ContextFlyout is not null);
        if (owner is Border { DataContext: Models.Chat.ChatMessageItem { HasMessageActions: false } } row &&
            row.Classes.Contains("messageRow")) args.Handled = true;
    }

    private readonly DownloadFileSaver _downloads = new(new WindowsDownloadDirectoryProvider());

    internal TextChatView(IDownloadDirectoryProvider downloadDirectory) : this()
    {
        _downloads = new DownloadFileSaver(downloadDirectory);
    }

    private Flyout? _emojiFlyout;
    private ViewModels.Chat.EmojiPickerViewModel? _emojiPicker;
    private Models.Chat.ChatMessageItem? _reactionTarget;
    private ViewModels.Chat.TextChatViewModel? _emojiOwner;
    private Guid? _emojiChannel;
    private Control? _focusBeforeEmoji;
    private ImageViewer? _imageViewer;
    private OverlayLayer? _imageLayer;
    private Models.Chat.ChatMessageItem? _imageMessage;
    private ViewModels.Chat.TextChatViewModel? _imageOwner;
    private Control? _focusBeforeImage;

    private async Task DownloadAttachmentAsync(ViewModels.Chat.TextChatViewModel owner, FileAttachmentDto attachment,
        CancellationToken cancellationToken,
        bool throwOnError = false)
    {
        var source = owner.CaptureAttachmentSource(attachment);
        if (source is null)
        {
            if (throwOnError) throw new InvalidOperationException("The attachment is no longer available in this conversation.");
            return;
        }
        var row = owner.Downloads.Start(attachment.FileName, attachment.Size,
            (progress, token) => owner.WithAttachmentAccessAsync<string>(source, accessToken =>
                _downloads.SaveAsync(attachment.FileName,
                    (stream, writeToken) =>
                        owner.ReadAttachmentAsync(source, stream, progress: progress, cancellationToken: writeToken),
                    accessToken), token),
            source.ChannelId, cancellationToken);
        await row.Operation.WaitAsync();
        if (row.Operation.SavedPath is not null) owner.ReportDownloadSaved();
        else if (throwOnError)
            throw row.Operation.Failure ?? new OperationCanceledException(cancellationToken);
    }

    internal void ShowComposerEmojiPicker(object? sender)
    {
        if (DataContext is not ViewModels.Chat.TextChatViewModel { CanCompose: true } owner || sender is not Control anchor) return;
        _composerFormatting.DismissOverlay();
        ShowEmojiPicker(owner, anchor, null);
    }

    private void OnShowReactionPicker(object? sender, RoutedEventArgs _)
    {
        if (DataContext is not ViewModels.Chat.TextChatViewModel owner || sender is not Control { DataContext: Models.Chat.ChatMessageItem item } ||
            !owner.Messages.Contains(item) || !item.CanReact || item.IsBusy) return;
        // Menu activation closes its own popup before opening the grid at the message row.
        Dispatcher.UIThread.Post(() =>
        {
            if (!(_window is not null && ReferenceEquals(DataContext, owner) && owner.Messages.Contains(item) &&
                item.CanReact)) return;

            var anchor = _messages.ContainerFromIndex(owner.Messages.IndexOf(item)) ??
                         _composerView.EmojiButtonControl;
            ShowEmojiPicker(owner, anchor, item);
        });
    }

    private void ShowEmojiPicker(ViewModels.Chat.TextChatViewModel owner, Control anchor, Models.Chat.ChatMessageItem? reaction)
    {
        var window = _window;
        if (window is null || !ReferenceEquals(TopLevel.GetTopLevel(anchor), window)) return;
        CloseEmojiPicker();
        _emojiOwner = owner;
        _emojiChannel = owner.SelectedSummary?.Id;
        _reactionTarget = reaction;
        _focusBeforeEmoji = reaction is null ? _composerView.Editor : anchor;
        var picker = _emojiPicker = ViewModels.Chat.EmojiPickerViewModel.CreateForServer(owner.ServerEmojis);
        picker.EmojiSelected += OnEmojiSelected;
        _emojiFlyout = EmojiPickerView.CreateFlyout(picker, window);
        _emojiFlyout.Placement = PlacementMode.TopEdgeAlignedRight;
        UiPopupMotion.Attach(_emojiFlyout);
        if (_emojiFlyout.Popup is { } popup) popup.ShouldUseOverlayLayer = true;
        _emojiFlyout.Closed += OnEmojiFlyoutClosed;
        window.AddHandler(KeyDownEvent, OnEmojiWindowKeyDown, RoutingStrategies.Tunnel, true);
        _emojiFlyout.ShowAt(anchor);
    }

    private void OnEmojiSelected(string emoji) =>
        UiEvent.Observe(InsertEmojiOrReactAsync(emoji));

    private async Task InsertEmojiOrReactAsync(string emoji)
    {
        var owner = _emojiOwner;
        var target = _reactionTarget;
        var channel = _emojiChannel;
        CloseEmojiPicker(true);
        if (owner is null || !ReferenceEquals(DataContext, owner) || owner.SelectedSummary?.Id != channel) return;
        if (target is not null)
        {
            await owner.ReactAsync(target, emoji);
            return;
        }

        if (!owner.CanCompose) return;
        var composer = _composerView.EmojiEditor;
        var text = composer.Text ?? string.Empty;
        var start = Math.Clamp(Math.Min(composer.SelectionStart, composer.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(composer.SelectionStart, composer.SelectionEnd), start, text.Length);
        if (composer.ReplaceRange(start, end, emoji)) composer.Focus();
    }

    private void OnEmojiFlyoutClosed(object? sender, EventArgs args)
    {
        CloseEmojiPicker();
    }

    private void OnEmojiWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (!(_emojiFlyout is not null && ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                ShortcutDefaultModifiers.Any))) return;

        args.Handled = true;
        CloseEmojiPicker(true);
    }

    private void CloseEmojiPicker(bool animate = false)
    {
        var flyout = _emojiFlyout;
        var picker = _emojiPicker;
        _emojiFlyout = null;
        if (picker is not null) picker.EmojiSelected -= OnEmojiSelected;
        if (flyout is not null)
        {
            flyout.Closed -= OnEmojiFlyoutClosed;

            void Release(object? sender, EventArgs args)
            {
                flyout.Closed -= Release;
                flyout.Content = null;
                picker?.Dispose();
            }

            if (animate && flyout.IsOpen)
            {
                flyout.Closed += Release;
                flyout.Hide();
            }
            else
            {
                UiPopupMotion.HideImmediately(flyout);
                Release(null, EventArgs.Empty);
            }
        }
        else
        {
            picker?.Dispose();
        }

        _emojiPicker = null;
        _emojiOwner = null;
        _emojiChannel = null;
        _reactionTarget = null;
        _window?.RemoveHandler(KeyDownEvent, OnEmojiWindowKeyDown);
        var focus = _focusBeforeEmoji;
        _focusBeforeEmoji = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true } &&
            ReferenceEquals(TopLevel.GetTopLevel(focus), _window)) focus.Focus();
    }

    private void OnAttachmentDownloadRequested(object? sender, AttachmentActionEventArgs args)
    {
        if (DataContext is ViewModels.Chat.TextChatViewModel owner)
            _ = DownloadAttachmentAsync(owner, args.Attachment, CancellationToken.None);
    }

    private void OnAttachmentPreviewRequested(object? sender, AttachmentActionEventArgs args)
    {
        if (DataContext is not ViewModels.Chat.TextChatViewModel { CanDownloadAttachments: true } owner || _window is null ||
            sender is not Control control) return;
        var message = control.GetVisualAncestors().Select(item => (item as Control)?.DataContext)
            .OfType<Models.Chat.ChatMessageItem>().FirstOrDefault();
        if (message is null || !owner.Messages.Contains(message)) return;
        var images = message.Attachments.Where(item => !item.IsUnavailable && AttachmentImageInfo.IsImage(item))
            .ToArray();
        var index = Array.FindIndex(images, item => item.AttachmentId == args.Attachment.AttachmentId);
        if (index < 0) return;
        CloseImageViewer();
        CloseEmojiPicker();
        var layer = OverlayLayer.GetOverlayLayer(this);
        if (layer is null) return;
        var viewer = _imageViewer = new ImageViewer();
        _imageLayer = layer;
        _imageMessage = message;
        _imageOwner = owner;
        _focusBeforeImage = _window.FocusManager.GetFocusedElement() as Control;
        viewer.Width = _window.ClientSize.Width;
        viewer.Height = _window.ClientSize.Height;
        viewer.Closed += OnImageViewerClosed;
        viewer.Dismissing += OnImageViewerDismissing;
        KeyboardNavigation.SetTabNavigation(viewer, KeyboardNavigationMode.Cycle);
        layer.Children.Add(viewer);
        _window.AddHandler(KeyDownEvent, OnImageWindowKeyDown, RoutingStrategies.Tunnel, true);
        _window.PropertyChanged += OnImageWindowSizeChanged;
        viewer.Open(images, index, owner.ReadAttachmentImage,
            (attachment, _) => DownloadAttachmentAsync(owner, attachment, CancellationToken.None, throwOnError: true),
            (control as Controls.Chat.AttachmentCard)?.PreviewSurface ?? control, (control as Controls.Chat.AttachmentCard)?.AcquirePreview());
        viewer.SetDownloadProgress(owner.Downloads);
        viewer.Focus();
        ReportVisibility();
    }

    private void OnImageWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (!(_imageViewer is not null && ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                ShortcutDefaultModifiers.Any))) return;

        args.Handled = true;
        _imageViewer.Dismiss();
    }

    private void OnImageWindowSizeChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs args)
    {
        if (!(_imageViewer is not null && _window is not null && args.Property == TopLevel.ClientSizeProperty)) return;

        _imageViewer.Width = _window.ClientSize.Width;
        _imageViewer.Height = _window.ClientSize.Height;
    }

    private void OnImageViewerClosed(object? sender, EventArgs args)
    {
        CloseImageViewer();
    }

    private void OnImageViewerDismissing(object? sender, EventArgs args)
    {
        var focus = _focusBeforeImage;
        _focusBeforeImage = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }

    private void CloseImageViewer()
    {
        var viewer = _imageViewer;
        if (viewer is null) return;
        _imageViewer = null;
        viewer.Closed -= OnImageViewerClosed;
        viewer.Dismissing -= OnImageViewerDismissing;
        viewer.Close();
        _imageLayer?.Children.Remove(viewer);
        _imageLayer = null;
        _imageOwner = null;
        _imageMessage = null;
        if (_window is not null)
        {
            _window.RemoveHandler(KeyDownEvent, OnImageWindowKeyDown);
            _window.PropertyChanged -= OnImageWindowSizeChanged;
        }

        var focus = _focusBeforeImage;
        _focusBeforeImage = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
        ReportVisibility();
    }

    private void QueueChatPopupValidation()
    {
        if (_popupValidationQueued) return;
        _popupValidationQueued = true;
        // A channel update raises many row and permission notifications synchronously.
        // Validate their final state once before rendering instead of walking the entire
        // visual tree for each notification. Attachment access bindings still revoke immediately.
        Dispatcher.UIThread.Post(() =>
        {
            _popupValidationQueued = false;
            if (_window is not null) ValidateChatPopups();
        }, DispatcherPriority.Normal);
    }

    private void ValidateChatPopups()
    {
        var available = DataContext is ViewModels.Chat.TextChatViewModel { CanDownloadAttachments: true } model
            ? model.Messages.Where(row => !row.IsDeleted && row.Message.ChannelId == model.SelectedSummary?.Id)
                .SelectMany(row => row.Attachments).Where(file => !file.IsUnavailable)
                .Select(file => (file.AttachmentId, file.FileId)).ToHashSet()
            : [];
        foreach (var card in this.GetVisualDescendants().OfType<Controls.Chat.AttachmentCard>())
            if (card.Attachment is not { } file || !available.Contains((file.AttachmentId, file.FileId)))
                card.StopVideo();

        if (_emojiOwner is { } owner && (!ReferenceEquals(DataContext, owner) ||
                                         owner.SelectedSummary?.Id != _emojiChannel ||
                                         (_reactionTarget is { } reaction
                                             ? !owner.Messages.Contains(reaction) || !reaction.CanReact
                                             : !owner.CanCompose))) CloseEmojiPicker();
        if (_imageOwner is { } imageOwner && (!ReferenceEquals(DataContext, imageOwner) ||
                                              !imageOwner.CanDownloadAttachments ||
                                              _imageMessage is not { } message ||
                                              !imageOwner.Messages.Contains(message) || message.IsDeleted ||
                                              message.Message.ChannelId != imageOwner.SelectedSummary?.Id ||
                                              _imageViewer?.CurrentAttachment is not { } current ||
                                              !message.Attachments.Any(item =>
                                                  item.AttachmentId == current.AttachmentId && !item.IsUnavailable)))
            CloseImageViewer();
    }

    private void CloseChatPopups()
    {
        CloseMentionSuggestions();
        CloseEmojiPicker();
        CloseImageViewer();
        foreach (var card in this.GetVisualDescendants().OfType<Controls.Chat.AttachmentCard>()) card.StopVideo();
    }
}
