using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Lucide.Avalonia;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Text;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Controls;

namespace Rokat.Desktop.Notifications;

/// <summary>Displays a themed desktop notification and any action it supports.</summary>
internal sealed partial class NotificationToastWindow : Window
{
    private const uint WsExNoActivate = 0x08000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExAppWindow = 0x00040000;
    private const uint WmMouseActivate = 0x0021;
    private const nint MaNoActivate = 3;

    private readonly bool _isVoiceInvite;
    private bool _hasPreview;
    private readonly bool _alwaysShowPreview;
    private StatusCountdown? _progress;
    private bool _hasDraft;
    private OperationVisual? _operationVisual;

    internal StatusCard? OperationCard => _operationVisual?.Card;

    // Keep the declaring StatusStack as logical parent: inherited DataContext, localized
    // bindings and commands still belong to the source, not the notification window.
    private sealed class OperationVisual : Control
    {
        internal StatusCard Card { get; }
        private readonly bool _ownsLogicalCard;

        internal OperationVisual(StatusCard card)
        {
            Card = card;
            // Programmatic notices/snapshots have no source StatusStack. They require
            // a logical parent for inherited styles, dynamic resources and templates.
            _ownsLogicalCard = card.Parent is null;
            if (_ownsLogicalCard) LogicalChildren.Add(card);
            VisualChildren.Add(card);
        }

        internal void Detach()
        {
            VisualChildren.Remove(Card);
            if (_ownsLogicalCard) LogicalChildren.Remove(Card);
        }
        protected override Size MeasureOverride(Size availableSize)
        {
            Card.Measure(availableSize);
            return Card.DesiredSize;
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            Card.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }

    internal static NotificationToastWindow Operation(StatusCard card, bool isFileTransfer = false)
    {
        var window = new NotificationToastWindow(string.Empty, string.Empty, string.Empty, false,
            isInformational: true);
        window._operationIsFileTransfer = isFileTransfer;
        window.ReplaceOperation(card);
        return window;
    }

    internal void ReplaceOperation(StatusCard card)
    {
        _operationVisual?.Detach();
        card.PrepareForDesktop();
        Content = _operationVisual = new OperationVisual(card);
    }

    internal StatusLifetime? CurrentLifetime { get; private set; }
    internal bool IsSendingReply => ReplyInput.IsReadOnly;
    private bool _operationIsFileTransfer;
    internal bool IsFileTransfer => _operationIsFileTransfer || TransferIcon.IsVisible;
    internal bool IsTransferProgress => TransferProgress.IsVisible;
    internal bool IsEditingReply => _hasDraft || ReplyPanel.IsKeyboardFocusWithin || IsSendingReply;

    public event Action? OpenRequested;
    public event Action? DismissRequested;
    public event Action? CallAccepted;
    public event Action? CallDeclined;
    public event Action<string>? ReplyRequested;

    public static NotificationToastWindow IncomingCall(string peerName) =>
        new(peerName, Strings.Get("DirectCallIncoming"), string.Empty, showMessageText: false, isIncomingCall: true);

    public static NotificationToastWindow IncomingFile(string peerName, string fileName, bool showMessageText) =>
        new(peerName, Strings.Get("DirectFileNotification"), fileName, showMessageText);

    public static NotificationToastWindow IncomingFile(string peerName, DirectFileOverview offer, bool showMessageText) =>
        offer.Files.Count == 0 ? IncomingFile(peerName, offer.Name, showMessageText) :
            new(peerName, string.Format(Strings.Culture, Strings.Get("DirectFiles_Offered"), offer.Files.Count),
                AttachmentImageInfo.FormatSize(offer.Size), showMessageText);

    /// <summary>Creates an actionable notification for a bot permission request.</summary>
    public static NotificationToastWindow BotProposal(string serverName, string botName, bool showMessageText) =>
        new(Strings.Get("BotProposalNotificationTitle"), serverName, botName, showMessageText);

    internal static NotificationToastWindow FileTransfer(string title, string context, string fileName,
        bool showFileName, LucideIconKind icon, double? progress = null)
    {
        var window = new NotificationToastWindow(title, context, fileName, showFileName, isInformational: true)
        {
            AuthorInitialText = { IsVisible = false },
            TransferIcon = { IsVisible = true, Kind = icon },
            PreviewTextBlock = { MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis },
            Countdown = { IsVisible = progress is null }
        };
        if (progress is not { } value)
        {
            window.TransferIcon.Classes.Add("success");
            window.Countdown.Classes.Add("success");
            return window;
        }

        window.TransferProgress.IsVisible = true;
        window.TransferProgress.Value = value;

        return window;
    }

    internal void UpdateTransferProgress(string title, string context, string fileName, bool showFileName,
        LucideIconKind icon, double progress)
    {
        ContextTextBlock.Text = context;
        AuthorNameText.Text = title;
        TransferIcon.Kind = icon;
        PreviewTextBlock.Text = fileName;
        _hasPreview = !string.IsNullOrWhiteSpace(fileName);
        UpdatePreviewVisibility(showFileName);
        TransferProgress.Value = progress;
    }

    public NotificationToastWindow(TextNotification notification, bool showMessageText)
        : this((notification ?? throw new ArgumentNullException(nameof(notification))).AuthorName,
            notification.IsDirectMessage
                ? $"{Strings.Get("NotificationDirectMessage")} · {notification.ServerName}"
                : $"{notification.ServerName} · #{notification.ChannelName}",
            notification.Preview, showMessageText)
    {
        if (!notification.IsDirectMessage || notification.MessageId is null) return;
        PointerEntered += (_, _) =>
        {
            ReplyShortcut.Text = ShortcutBindings.GetDisplay(ShortcutAction.SendMessage);
            ReplyPanel.IsExpanded = true;
        };
        PointerExited += (_, _) => UpdateReplyVisibility();
        ReplyPanel.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsKeyboardFocusWithinProperty) UpdateReplyVisibility();
        };
        // Keep the toast passive until the user explicitly clicks into the editor.
        ReplyInput.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(ReplyInput).Properties.IsLeftButtonPressed) return;
            Activate();
            ReplyInput.Focus(NavigationMethod.Pointer);
        }, RoutingStrategies.Tunnel);
        ReplyInput.AddHandler(KeyDownEvent, OnReplyKeyDown, RoutingStrategies.Tunnel);
        ReplyInput.TextChanging += (_, _) => OnReplyTextChanged();
    }

    public NotificationToastWindow(QuickNotificationReceived notification, string serverName, bool showMessageText)
        : this((notification ?? throw new ArgumentNullException(nameof(notification))).SenderDisplayName,
            $"{Strings.Get(notification.VoiceChannelId is not null
                ? "QuickNotificationVoiceInviteContext"
                : "QuickNotificationMessageContext")} · {serverName}",
            notification.VoiceChannelId is not null
                ? $"#{notification.VoiceChannelName ?? string.Empty}"
                : notification.Message ?? string.Empty,
            showMessageText, isVoiceInvite: notification.VoiceChannelId is not null,
            isInformational: notification.VoiceChannelId is null)
    {
    }

    public static NotificationToastWindow MemberModeration(string serverName, string? channelName,
        string actions) => new(Strings.Get("MemberModerationNoticeAuthor"),
        string.IsNullOrWhiteSpace(channelName)
            ? $"{serverName} · {Strings.Get("MemberModerationNoticeContext")}"
            : $"{serverName} · #{channelName}",
        actions, showMessageText: true, isInformational: true, alwaysShowPreview: true);

    private NotificationToastWindow(string authorNameText, string contextValue, string previewText,
        bool showMessageText, bool isVoiceInvite = false, bool isInformational = false,
        bool isIncomingCall = false, bool alwaysShowPreview = false)
    {
        InitializeComponent();
        Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) =>
            (style, (exStyle | WsExNoActivate | WsExToolWindow) & ~WsExAppWindow));
        Win32Properties.AddWndProcHookCallback(this, static (_, message, _, _, ref handled) =>
        {
            if (message != WmMouseActivate) return 0;
            handled = true;
            return MaNoActivate;
        });

        ContextTextBlock.Text = contextValue;
        AuthorNameText.Text = authorNameText;
        PreviewTextBlock.Text = previewText;
        _hasPreview = !string.IsNullOrWhiteSpace(previewText);
        OpenButton.IsVisible = !isInformational;
        NotificationBody.IsHitTestVisible = isInformational;
        if (isInformational)
        {
            PreviewScroll.MaxHeight = 144;
            PreviewScroll.IsHitTestVisible = true;
            PreviewScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else if (!isVoiceInvite)
        {
            PreviewTextBlock.MaxLines = 2;
            PreviewTextBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        _isVoiceInvite = isVoiceInvite;
        _alwaysShowPreview = alwaysShowPreview;
        EnterButton.IsVisible = isVoiceInvite;
        CallActions.IsVisible = isIncomingCall;
        Countdown.IsVisible = !isIncomingCall;
        UpdatePreviewVisibility(showMessageText);
    }

    internal Size MeasureForPlacement()
    {
        if (IsVisible && ClientSize.Width > 0 && ClientSize.Height > 0) return ClientSize;
        // A hidden window measures to zero. Its card may have changed since it left the stack.
        var width = Math.Min(Width, MaxWidth);
        var content = (Control?)_operationVisual ?? Card;
        content.Measure(new Size(width, MaxHeight));
        return new Size(width, content.DesiredSize.Height);
    }

    public void StartCountdown(Action dismiss)
    {
        CurrentLifetime = new StatusLifetime(StatusLifetime.DurationFor(StatusCategory.Ordinary));
        CurrentLifetime.Track(dismiss);
        _progress = new StatusCountdown(this, Countdown, CurrentLifetime);
        if (_hasDraft) CurrentLifetime.Pause();
    }

    public void UpdatePreviewVisibility(bool showMessageText)
    {
        PreviewScroll.IsVisible = (_alwaysShowPreview || _isVoiceInvite || showMessageText) && _hasPreview;
    }

    private void UpdateReplyVisibility() => ReplyPanel.IsExpanded = IsPointerOver || IsEditingReply;

    private void OnReplyTextChanged()
    {
        var hasDraft = !string.IsNullOrEmpty(ReplyInput.Text);
        if (hasDraft != _hasDraft)
        {
            _hasDraft = hasDraft;
            if (hasDraft) CurrentLifetime?.Pause();
            else CurrentLifetime?.Resume();
            UpdateReplyVisibility();
        }
        ReplyError.IsVisible = false;
        ReplyHint.IsVisible = !IsSendingReply;
        SendReplyButton.IsEnabled = !IsSendingReply && !string.IsNullOrWhiteSpace(ReplyInput.Text);
    }

    private void OnReplyKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.SendMessage, args)) return;
        args.Handled = true;
        SendReply();
    }

    private void OnSendReplyClick(object? sender, RoutedEventArgs args) => SendReply();

    private void SendReply()
    {
        if (ReplyRequested is not { } send || IsSendingReply || string.IsNullOrWhiteSpace(ReplyInput.Text)) return;
        ReplyInput.IsReadOnly = true;
        SendReplyButton.IsEnabled = false;
        ReplyHint.IsVisible = false;
        ReplyError.IsVisible = false;
        ReplyProgress.IsVisible = true;
        send(ReplyInput.Text);
    }

    internal void ShowReplyError(string error)
    {
        ReplyProgress.IsVisible = false;
        ReplyHint.IsVisible = false;
        ReplyInput.IsReadOnly = false;
        SendReplyButton.IsEnabled = true;
        ReplyError.Text = error;
        ReplyError.IsVisible = true;
        if (IsActive) ReplyInput.Focus();
    }

    internal Task FadeOutReplyAsync()
    {
        IsHitTestVisible = false;
        return UiMotion.Animate(Card, null, null, 0, null, UiMotion.ExitDuration);
    }

    private void OnOpenClick(object? sender, RoutedEventArgs args) => OpenRequested?.Invoke();

    private void OnDismissClick(object? sender, RoutedEventArgs args) => DismissRequested?.Invoke();

    private void OnCallAcceptClick(object? sender, RoutedEventArgs args) => CallAccepted?.Invoke();

    private void OnCallDeclineClick(object? sender, RoutedEventArgs args) => CallDeclined?.Invoke();

    protected override void OnClosed(EventArgs e)
    {
        _operationVisual?.Detach();
        _progress?.Dispose();
        CurrentLifetime?.Dispose();
        base.OnClosed(e);
    }
}
