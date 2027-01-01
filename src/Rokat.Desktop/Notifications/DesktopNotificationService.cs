using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Text;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Controls;
using Serilog;

namespace Rokat.Desktop.Notifications;

/// <summary>Owns the lifetime and placement of the desktop notification windows on the UI thread.</summary>
internal sealed partial class DesktopNotificationService : INotificationService, IDisposable
{
    private const double EdgeInset = 16;
    private const double CardGap = 8;

    private readonly DesktopNotificationSettingsViewModel _settings;
    private readonly TextNotificationDeliveryGuard _delivery = new();
    private readonly List<VisibleNotification> _visible = new(StatusLifetime.MaximumVisible);
    private Screens? _screens;
    private DirectMessageService? _directMessages;
    // Each suppression change advances the generation. An odd generation suppresses display.
    private int _displayGeneration;
    private int _checkDirectMessagesScheduled;
    private Guid? _dismissedCallId;
    private bool _doNotDisturb;
    private bool _arrangeScheduled;
    private volatile bool _disposed;

    public DesktopNotificationService(DesktopNotificationSettingsViewModel settings)
    {
        _settings = settings;
        _displayGeneration = settings.Enabled ? 0 : 1;
        _settings.PropertyChanged += OnSettingsChanged;
    }

    public event Action<TextNotificationActivation>? Activated;

    internal static DesktopNotificationService? OperationHost { get; private set; }
    internal IReadOnlyList<NotificationToastWindow> VisibleWindows => _visible.Select(entry => entry.Window).ToArray();

    internal void RegisterOperationHost()
    {
        var previous = OperationHost;
        OperationHost = this;
        if (previous is null || ReferenceEquals(previous, this)) return;
        // Startup and the unlocked shell use different settings instances. Transfer
        // completed feedback without resetting its deadline or keeping startup controls.
        foreach (var entry in previous._visible.ToArray())
        {
            if (entry.Window.OperationCard is not { } card) continue;
            var snapshot = entry.OperationSnapshot;
            previous.Remove(entry, dismissOperation: false);
            if (!card.IsPending && snapshot is { Clock.IsDismissed: false })
                SynchronizeOperations([snapshot.Restore()]);
        }
    }

    /// <summary>One publisher for operation results, in the same corner as message notifications.</summary>
    internal void ShowOperationStatus(string text, string? description, bool isError, StatusCategory category,
        object eventKey, TextContextKey context = default, CancellationToken token = default)
    {
        var card = new StatusCard { Text = text, Description = description, IsError = isError,
            Category = category, EventKey = eventKey, DesktopPrivacySensitive = true };
        SynchronizeOperations([card], context, token);
    }

    internal void SynchronizeOperations(IEnumerable<StatusCard> cards, TextContextKey context = default,
        CancellationToken token = default)
    {
        if (_disposed || token.IsCancellationRequested) return;
        foreach (var card in cards.ToArray())
        {
            var existing = _visible.FirstOrDefault(entry => ReferenceEquals(entry.Window.OperationCard, card));
            if (existing is not null)
            {
                if (!card.CanPresentDesktop) Remove(existing, dismissOperation: false);
                continue;
            }
            if (!card.CanPresentDesktop) continue;
            if (IsSuppressed(_displayGeneration))
            {
                card.DismissDesktop();
                continue;
            }
            if (_screens?.Primary is not { } screen) continue;
            var identity = card.DesktopIdentity;
            if (_visible.Any(entry => entry.Window.OperationCard is { } shown &&
                                      ReferenceEquals(shown.DesktopIdentity, identity)))
                continue;
            card.DesktopOwner = this;
            var window = NotificationToastWindow.Operation(card, isFileTransfer: token.CanBeCanceled);
            card.SetDesktopPreviewVisibility(_settings.ShowMessageText);
            var entry = new VisibleNotification(window, _delivery.Capture(context, Guid.Empty), null, token,
                survivesContextClose: !token.CanBeCanceled) { OperationSnapshot = card.SnapshotDesktop() };
            PresentWindow(entry, screen);
        }
    }

    internal void RefreshOperation(StatusCard card)
    {
        var entry = _visible.FirstOrDefault(item => ReferenceEquals(item.Window.OperationCard, card));
        if (entry is null) return;
        if (!card.CanPresentDesktop || _visible.Any(other => !ReferenceEquals(other, entry) &&
                other.Window.OperationCard is { } shown && ReferenceEquals(shown.DesktopIdentity, card.DesktopIdentity)))
            Remove(entry, dismissOperation: false);
        else
        {
            entry.OperationSnapshot = card.SnapshotDesktop();
            ScheduleArrange();
        }
    }

    /// <summary>Shows a link to review a bot's requested permissions.</summary>
    public void ShowBotProposal(TextContextKey context, string serverName, string botName, Guid installationId,
        Func<Task> open, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _displayGeneration);
        if (_disposed || IsSuppressed(generation) || cancellationToken.IsCancellationRequested) return;
        var ticket = _delivery.Capture(context, installationId);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Present);
            return;
        }

        Present();
        return;

        void Present()
        {
            if (_disposed || generation != _displayGeneration || cancellationToken.IsCancellationRequested ||
                !_delivery.IsCurrent(ticket) || _screens?.Primary is not { } screen) return;
            var window = NotificationToastWindow.BotProposal(serverName, botName, _settings.ShowMessageText);
            PresentWindow(new VisibleNotification(window, ticket, null, cancellationToken, open), screen);
        }
    }

    public void ShowQuickNotification(TextContextKey context, string serverName, QuickNotificationReceived notification,
        Func<Task>? enterVoice, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _displayGeneration);
        if (_disposed || IsSuppressed(generation) || cancellationToken.IsCancellationRequested) return;
        var ticket = _delivery.Capture(context, notification.VoiceChannelId ?? Guid.Empty);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Present);
            return;
        }

        Present();

        return;

        void Present()
        {
            if (_disposed || generation != _displayGeneration || cancellationToken.IsCancellationRequested ||
                !_delivery.IsCurrent(ticket) || _screens?.Primary is not { } screen) return;
            var window = new NotificationToastWindow(notification, serverName, _settings.ShowMessageText);
            var entry = new VisibleNotification(window, ticket, null, cancellationToken, enterVoice);
            PresentWindow(entry, screen);
        }
    }

    public void ShowMemberModerationNotice(TextContextKey context, string serverName, string? channelName,
        string actions)
    {
        var generation = Volatile.Read(ref _displayGeneration);
        if (_disposed || IsSuppressed(generation)) return;
        var ticket = _delivery.Capture(context, Guid.Empty);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Present);
            return;
        }

        Present();
        return;

        void Present()
        {
            if (_disposed || generation != _displayGeneration ||
                _screens?.Primary is not { } screen) return;
            var window = NotificationToastWindow.MemberModeration(serverName, channelName, actions);
            var entry = new VisibleNotification(window, ticket, null, CancellationToken.None,
                survivesContextClose: true);
            PresentWindow(entry, screen);
        }
    }

    public void ShowIncomingCall(DirectCallOverview call, Func<Task> open, CancellationToken token)
    {
        if (_disposed || IsSuppressed(_displayGeneration) || token.IsCancellationRequested ||
            _screens?.Primary is not { } screen || _dismissedCallId == call.Id ||
            _directMessages?.Call is not { State: DirectCallState.Incoming } current || current.Id != call.Id ||
            _visible.Any(entry => entry.CallId == call.Id)) return;
        var ticket = CaptureConversation(call.Conversation);
        var window = NotificationToastWindow.IncomingCall(call.PeerName);
        var entry = new VisibleNotification(window, ticket, null, token, open, call.Id);
        window.CallAccepted += () => _ = RespondToCallAsync(entry, accept: true);
        window.CallDeclined += () => _ = RespondToCallAsync(entry, accept: false);
        PresentWindow(entry, screen);
    }

    public void ShowIncomingFile(DirectFileNotification file, Func<Task> open, CancellationToken token)
    {
        var offer = file.Offer;
        if (_disposed || IsSuppressed(_displayGeneration) || token.IsCancellationRequested ||
            _screens?.Primary is not { } screen ||
            _directMessages?.GetFileOfferNotification(offer.Conversation)?.Offer.Id != offer.Id ||
            _visible.Any(entry => entry.FileOffer is { } existing && existing.Id == offer.Id &&
                existing.Conversation == offer.Conversation))
            return;
        var window = NotificationToastWindow.IncomingFile(file.PeerName, offer, _settings.ShowMessageText);
        PresentWindow(new VisibleNotification(window, CaptureConversation(offer.Conversation), null, token, open,
            fileOffer: offer), screen);
    }

    private TextNotificationDeliveryTicket CaptureConversation(DirectConversationKey key) =>
        _delivery.Capture(new TextContextKey(key.InstanceId, key.ProfileId), key.PeerId);

    public void AttachScreens(Screens screens)
    {
        _screens = screens;
        _screens.Changed += OnScreensChanged;
    }

    public void AttachDirectMessages(DirectMessageService directMessages)
    {
        _directMessages = directMessages;
        directMessages.Changed += OnDirectMessagesChanged;
        directMessages.CallChanged += OnDirectMessagesChanged;
        directMessages.TransferChanged += OnFileTransferChanged;
    }

    public Task ShowAsync(TextNotification notification, CancellationToken cancellationToken = default)
    {
        var generation = Volatile.Read(ref _displayGeneration);
        if (_disposed || IsSuppressed(generation)) return Task.CompletedTask;
        var ticket = _delivery.Capture(notification.Context, notification.ChannelId);
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(Present, DispatcherPriority.Normal, cancellationToken).GetTask();

        Present();
        return Task.CompletedTask;

        void Present()
        {
            if (_disposed || generation != _displayGeneration || !_delivery.IsCurrent(ticket)) return;
            Show(notification, ticket, cancellationToken);
        }
    }

    public Task CancelAsync(TextContextKey context, Guid? channelId = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.CompletedTask;
        _delivery.Cancel(context, channelId);
        // A cancelled wait must still retract notifications whose content is no longer eligible.
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(Retract).GetTask().WaitAsync(cancellationToken);

        Retract();
        return Task.CompletedTask;

        void Retract()
        {
            foreach (var entry in _visible.ToArray())
                if (!entry.SurvivesContextClose && !_delivery.IsCurrent(entry.Ticket)) Remove(entry);
        }
    }

    public void SetDoNotDisturb(bool enabled)
    {
        _doNotDisturb = enabled;
        UpdateSuppression();
    }

    internal void ApplyDevicePolicy(TextContextKey context, bool messages, bool invitations)
    {
        foreach (var entry in _visible.ToArray())
            if (entry.Ticket.Context == context && !entry.SurvivesContextClose &&
                !(entry.CallId is not null || entry.FileOffer is not null ? invitations : messages))
                Remove(entry);
    }

    private void Show(TextNotification notification, TextNotificationDeliveryTicket ticket, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_screens?.Primary is not { } screen) return;
        DirectMessageArrival? directMessage = null;
        if (notification.IsDirectMessage)
        {
            if (notification.MessageId is not { } id) return;
            directMessage = new DirectMessageArrival(new DirectConversationKey(ticket.Context.InstanceId,
                ticket.Context.ProfileId, ticket.Channel), id);
            if (_directMessages?.CanKeepNotification(directMessage) != true) return;
        }
        var window = new NotificationToastWindow(notification, _settings.ShowMessageText);
        var entry = new VisibleNotification(window, ticket, directMessage, token);
        if (directMessage is not null) window.ReplyRequested += text => _ = ReplyAsync(entry, text);
        PresentWindow(entry, screen);
    }

    internal void PresentWindow(VisibleNotification entry, Screen screen)
    {
        var window = entry.Window;
        if (_visible.Count >= StatusLifetime.MaximumVisible &&
            _visible.FirstOrDefault(item => !item.IsPinned) is { } oldest)
            Remove(oldest);
        window.OpenRequested += () => Open(entry);
        window.DismissRequested += () =>
        {
            if (entry.CallId is { } id) _dismissedCallId = id;
            if (entry == _transferProgress) _transferProgressDismissed = true;
            Remove(entry);
        };
        window.SizeChanged += OnWindowSizeChanged;
        window.Closed += (_, _) => Remove(entry, closeWindow: false);

        // Keep the editor under the pointer while new notifications arrive.
        var pinned = _visible.FindIndex(item => item.IsPinned);
        if (entry.CallId is null && pinned >= 0) _visible.Insert(pinned, entry);
        else _visible.Add(entry);
        try
        {
            Arrange(screen);
            if (!_visible.Contains(entry)) return;
            if (entry.CallId is null && !window.IsTransferProgress && window.OperationCard is null)
                window.StartCountdown(() => Remove(entry));
            entry.Registration = entry.Token.Register(() => Dispatcher.UIThread.Post(() => Remove(entry)));
            ScheduleArrange();
        }
        catch
        {
            Remove(entry);
            throw;
        }
    }

    internal void DetachOperations(IEnumerable<StatusCard> cards)
    {
        foreach (var card in cards.ToArray())
        {
            var entry = _visible.FirstOrDefault(item => ReferenceEquals(item.Window.OperationCard, card));
            if (entry is null) continue;
            var snapshot = entry.OperationSnapshot;
            if (card.IsPending || snapshot is not { Clock.IsDismissed: false })
            {
                Remove(entry, dismissOperation: false);
                continue;
            }

            // Preserve position, identity and timer while releasing the visual/logical owner.
            var replacement = snapshot.Restore();
            card.DesktopOwner = null;
            replacement.DesktopOwner = this;
            replacement.SetDesktopPreviewVisibility(_settings.ShowMessageText);
            entry.Window.ReplaceOperation(replacement);
            ScheduleArrange();
        }
    }

    private void Open(VisibleNotification entry)
    {
        if (!_visible.Contains(entry)) return;
        Remove(entry);
        if (!CanActivate(entry)) return;
        var ticket = entry.Ticket;
        if (entry.OnActivated is not null)
        {
            _ = entry.OnActivated();
            return;
        }

        if (ticket.Channel == Guid.Empty) return;
        Activated?.Invoke(new TextNotificationActivation(ticket.Context, ticket.Channel,
            entry.DirectMessage is not null));
    }

    private async Task ReplyAsync(VisibleNotification entry, string text)
    {
        if (!_visible.Contains(entry)) return;
        if (!CanActivate(entry) || entry.DirectMessage is not { } arrival || _directMessages is not { } service)
        {
            Remove(entry);
            return;
        }

        try
        {
            await service.ReplyToNotificationAsync(arrival, text, entry.Token);
        }
        catch (OperationCanceledException) when (entry.Token.IsCancellationRequested)
        {
            Remove(entry);
            return;
        }
        catch (Exception exception)
        {
            if (exception is not DirectMessageActionException)
                Log.Logger.WriteSafeFailure(exception, "DirectMessage.NotificationReply");
            if (!_visible.Contains(entry)) return;
            if (!CanActivate(entry)) Remove(entry);
            else entry.Window.ShowReplyError(exception is DirectMessageActionException
                ? exception.Message : Strings.Get("NotificationReplyFailed"));
            return;
        }

        if (!_visible.Contains(entry)) return;
        try { await entry.Window.FadeOutReplyAsync(); }
        finally { Remove(entry); }
    }

    private async Task RespondToCallAsync(VisibleNotification entry, bool accept)
    {
        if (!_visible.Contains(entry) || !CanActivate(entry) || entry.CallId is not { } id ||
            _directMessages is not { } service) return;
        Remove(entry);
        try
        {
            if (accept) await service.AcceptCallAsync(id, entry.Token);
            else await service.EndCallAsync(id, entry.Token);
        }
        catch (OperationCanceledException) when (entry.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "DirectCall.NotificationResponse");
        }
    }

    private bool CanActivate(VisibleNotification entry) =>
        !_disposed && !IsSuppressed(_displayGeneration) && !entry.Token.IsCancellationRequested &&
        (entry.SurvivesContextClose || _delivery.IsCurrent(entry.Ticket)) &&
        IsCurrentPersonalNotification(entry, allowRead: true);

    private bool IsCurrentPersonalNotification(VisibleNotification entry, bool allowRead) =>
        (entry.DirectMessage is not { } direct ||
            _directMessages?.CanKeepNotification(direct, allowRead) == true) &&
        (entry.CallId is not { } callId ||
            _directMessages?.Call is { State: DirectCallState.Incoming } call && call.Id == callId &&
            _directMessages.CanNotifyInvitation(call.Conversation)) &&
        (entry.FileOffer is not { } offer ||
            _directMessages?.GetFileOfferNotification(offer.Conversation)?.Offer.Id == offer.Id);

    private void OnFileTransferChanged(DirectConversationKey key) => OnDirectMessagesChanged();

    private void Remove(VisibleNotification entry, bool closeWindow = true, bool dismissOperation = true)
    {
        if (!_visible.Remove(entry)) return;
        if (entry.Window.OperationCard is { } card)
        {
            card.DesktopOwner = null;
            if (dismissOperation) card.DismissDesktop();
        }
        if (entry == _transferProgress) _transferProgress = null;
        entry.Registration.Unregister();
        entry.Window.SizeChanged -= OnWindowSizeChanged;
        if (closeWindow) entry.Window.Close();
        ScheduleArrange();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(DesktopNotificationSettingsViewModel.Enabled):
                UpdateSuppression();
                break;
            case nameof(DesktopNotificationSettingsViewModel.ShowMessageText):
                foreach (var entry in _visible)
                {
                    entry.Window.OperationCard?.SetDesktopPreviewVisibility(_settings.ShowMessageText);
                    entry.Window.UpdatePreviewVisibility(_settings.ShowMessageText);
                }
                ScheduleArrange();
                break;
            case nameof(DesktopNotificationSettingsViewModel.Position):
                ScheduleArrange();
                break;
        }
    }

    private void UpdateSuppression()
    {
        var suppress = _doNotDisturb || !_settings.Enabled;
        if (IsSuppressed(_displayGeneration) == suppress) return;
        Interlocked.Increment(ref _displayGeneration);
        if (suppress) CloseAll();
        else RefreshTransferProgress();
    }

    private static bool IsSuppressed(int generation) => (generation & 1) != 0;

    private void OnDirectMessagesChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _checkDirectMessagesScheduled, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _checkDirectMessagesScheduled, 0);
            if (_disposed) return;
            for (var i = _visible.Count - 1; i >= 0; i--)
            {
                var entry = _visible[i];
                if (!IsCurrentPersonalNotification(entry, allowRead: entry.Window.IsEditingReply))
                    Remove(entry);
            }
        });
    }

    private void OnScreensChanged(object? sender, EventArgs args) => ScheduleArrange();

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs args) => ScheduleArrange();

    private void ScheduleArrange()
    {
        if (_disposed || _arrangeScheduled || _visible.Count == 0) return;
        _arrangeScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _arrangeScheduled = false;
            if (!_disposed && _screens?.Primary is { } screen) Arrange(screen);
        }, DispatcherPriority.Loaded);
    }

    private void Arrange(Screen screen)
    {
        var position = _settings.Position;
        var fromTop = position is DesktopNotificationPosition.TopLeft or DesktopNotificationPosition.TopRight;
        var fromLeft = position is DesktopNotificationPosition.TopLeft or DesktopNotificationPosition.BottomLeft;
        var area = screen.WorkingArea;
        var inset = ToPixels(EdgeInset, screen.Scaling);
        var gap = ToPixels(CardGap, screen.Scaling);
        var edge = fromTop ? area.Y + inset : area.Bottom - inset;

        var stack = new List<(VisibleNotification Entry, int Width, int Height)>(_visible.Count);
        foreach (var entry in _visible)
        {
            var window = entry.Window;
            window.MaxWidth = Math.Max(1, (area.Width - 2 * inset) / screen.Scaling);
            window.MaxHeight = Math.Max(1, (area.Height - 2 * inset) / screen.Scaling);
            var size = window.MeasureForPlacement();
            stack.Add((entry, ToPixels(size.Width, screen.Scaling), ToPixels(size.Height, screen.Scaling)));
        }

        // A call or a smaller work area can temporarily displace a draft. Restore it when space returns.
        while (stack.Count > 1 && (stack.Count > StatusLifetime.MaximumVisible ||
               stack.Sum(item => item.Height) + (stack.Count - 1) * gap > area.Height - 2 * inset))
        {
            var index = stack.FindIndex(item => !item.Entry.IsPinned);
            if (index < 0) index = stack.FindIndex(item => item.Entry.CallId is null && !item.Entry.Window.IsActive);
            if (index < 0) index = 0;
            var overflow = stack[index].Entry;
            stack.RemoveAt(index);
            if (!overflow.IsPinned) Remove(overflow);
            else if (overflow.Window.IsVisible) overflow.Window.Hide();
        }

        for (var i = stack.Count - 1; i >= 0; i--)
        {
            var (entry, width, height) = stack[i];
            var window = entry.Window;
            var x = fromLeft ? area.X + inset : area.Right - inset - width;
            var y = fromTop ? edge : edge - height;
            var location = new PixelPoint(x, y);
            if (window.Position != location) window.Position = location;
            if (!window.IsVisible) window.Show();
            edge += (fromTop ? 1 : -1) * (height + gap);
        }
    }

    private static int ToPixels(double value, double scaling) => (int)Math.Round(value * scaling);

    private void CloseAll()
    {
        for (var i = _visible.Count - 1; i >= 0; i--) Remove(_visible[i]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(OperationHost, this)) OperationHost = null;
        _transfers.Clear();
        _settings.PropertyChanged -= OnSettingsChanged;
        if (_screens is not null) _screens.Changed -= OnScreensChanged;
        if (_directMessages is not null)
        {
            _directMessages.Changed -= OnDirectMessagesChanged;
            _directMessages.CallChanged -= OnDirectMessagesChanged;
            _directMessages.TransferChanged -= OnFileTransferChanged;
        }
        CloseAll();
    }

    /// <summary>Retains the activation target and cancellation handles for one visible card.</summary>
    internal sealed class VisibleNotification(NotificationToastWindow window, TextNotificationDeliveryTicket ticket,
        DirectMessageArrival? directMessage, CancellationToken token, Func<Task>? onActivated = null, Guid? callId = null,
        DirectFileOverview? fileOffer = null, bool survivesContextClose = false)
    {
        public NotificationToastWindow Window { get; } = window;
        public TextNotificationDeliveryTicket Ticket { get; } = ticket;
        public DirectMessageArrival? DirectMessage { get; } = directMessage;
        public CancellationToken Token { get; } = token;
        public bool SurvivesContextClose { get; } = survivesContextClose;
        public Func<Task>? OnActivated { get; } = onActivated;
        public Guid? CallId { get; } = callId;
        public bool IsPinned => CallId is not null || Window.IsEditingReply || Window.IsTransferProgress ||
            Window.CurrentLifetime?.IsPaused == true || Window.OperationCard?.IsPending == true ||
            Window.OperationCard?.CurrentLifetime?.IsPaused == true;
        public DirectFileOverview? FileOffer { get; } = fileOffer;
        public StatusCard.DesktopSnapshot? OperationSnapshot { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
    }
}
