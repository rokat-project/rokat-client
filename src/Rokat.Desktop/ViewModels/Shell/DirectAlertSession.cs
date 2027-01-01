using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Notifications;
using Rokat.Desktop.Services.Audio;
using Rokat.Desktop.ViewModels.Chat;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes private alerts through the recipient's device policy and owns incoming call ringing.</summary>
internal sealed class DirectAlertSession(DirectMessageService inbox, DirectMessagesViewModel messages,
    INotificationService? notifier, IReadOnlyDictionary<TextContextKey, TextChatViewModel> chats,
    Func<TextContextKey, bool> isSilent, Func<DirectConversationKey, Task> open, ILogger logger,
    CancellationToken lifetime) : IDisposable
{
    private readonly DirectAlertBacklog _pending = new();
    private DirectCallRinger? _callRinger;
    private bool _disposed;
    public Func<bool>? IsForeground { get; set; }

    public void Start(IEventSoundPlayer? sound)
    {
        if (sound is not null) _callRinger = new DirectCallRinger(sound, logger);
        inbox.CallChanged += OnDirectCallChanged;
        inbox.Changed += OnDirectAlertPolicyChanged;
        inbox.TransferChanged += OnDirectFileTransferChanged;
        inbox.IncomingMessage += OnDirectMessage;
        if (notifier is not null) notifier.Activated += OnDirectMessageNotificationActivated;
    }

    public void Flush(TextContextKey key)
    {
        var pending = _pending.TakeFor(key);
        foreach (var message in pending.Messages) PresentDirectMessage(message);
        foreach (var conversation in pending.Files) OnDirectFileTransferChanged(conversation);
        UpdateCall();
    }

    private void OnDirectMessage(DirectMessageArrival message) => Dispatcher.UIThread.Post(() =>
        PresentDirectMessage(message));

    private void PresentDirectMessage(DirectMessageArrival message)
    {
        if (_disposed || lifetime.IsCancellationRequested) return;
        if (messages.IsViewingConversation(message.Key) &&
            IsForeground?.Invoke() == true)
        {
            _ = messages.MarkReadAsync(message.Key);
            return;
        }
        var key = new TextContextKey(message.Key.InstanceId, message.Key.ProfileId);
        if (!chats.TryGetValue(key, out var chat))
        {
            // The encrypted inbox can catch up while the server's notification policy is still loading.
            _pending.Enqueue(message);
            return;
        }
        if (isSilent(key) || chat.DeviceNotificationMode == DeviceNotificationMode.Disabled ||
            !(message.NotificationTarget ?? chat.IsNotificationDevice) ||
            notifier is null || inbox.GetNotification(message) is not { } notification)
            return;
        _ = ShowDirectMessageNotificationAsync(notifier, notification);
    }

    private bool CanNotifyInvitation(DirectConversationKey conversation)
    {
        var key = new TextContextKey(conversation.InstanceId, conversation.ProfileId);
        return chats.TryGetValue(key, out var chat) && DirectInvitationDevicePolicy.ShouldAlert(
            chat.DeviceNotificationMode, isSilent(key),
            inbox.CanNotifyInvitation(conversation));
    }

    private async Task ShowDirectMessageNotificationAsync(INotificationService service, TextNotification notification)
    {
        try
        {
            await service.ShowAsync(notification, lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception exception) { logger.WriteSafeFailure(exception, "DirectMessageNotification"); }
    }

    private void OnDirectMessageNotificationActivated(TextNotificationActivation activation)
    {
        if (!activation.IsDirectMessage) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || lifetime.IsCancellationRequested) return;
            _ = open(new DirectConversationKey(activation.Context.InstanceId, activation.Context.ProfileId, activation.ChannelId));
        });
    }

    private void OnDirectCallChanged() => Dispatcher.UIThread.Post(UpdateCall);

    private void OnDirectAlertPolicyChanged()
    {
        if (inbox.Call?.State == DirectCallState.Incoming) OnDirectCallChanged();
    }

    public void UpdateCall()
    {
        if (_disposed || lifetime.IsCancellationRequested) return;
        var call = inbox.Call;
        _callRinger?.Update(call, call is not null && !CanNotifyInvitation(call.Conversation));
        RefreshCallNotification();
    }

    public void RefreshCallNotification()
    {
        if (_disposed || lifetime.IsCancellationRequested ||
            inbox.Call is not { State: DirectCallState.Incoming } call ||
            !CanNotifyInvitation(call.Conversation) ||
            notifier is not DesktopNotificationService notifications ||
            IsForeground?.Invoke() == true) return;
        try
        {
            notifications.ShowIncomingCall(call, () => open(call.Conversation),
                lifetime);
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "DirectCall.Notification");
        }
    }

    private void OnDirectFileTransferChanged(DirectConversationKey key)
    {
        if (inbox.GetFileOfferNotification(key) is not { } file) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || lifetime.IsCancellationRequested) return;
            if (!chats.ContainsKey(new TextContextKey(key.InstanceId, key.ProfileId)))
            {
                _pending.EnqueueFile(key);
                return;
            }
            if (!CanNotifyInvitation(key) ||
                notifier is not DesktopNotificationService notifications ||
                (messages.IsViewingConversation(key) && IsForeground?.Invoke() == true))
                return;
            try
            {
                notifications.ShowIncomingFile(file, () => open(key),
                    lifetime);
            }
            catch (Exception exception)
            {
                logger.WriteSafeFailure(exception, "DirectFile.Notification");
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (notifier is not null) notifier.Activated -= OnDirectMessageNotificationActivated;
        inbox.CallChanged -= OnDirectCallChanged;
        inbox.Changed -= OnDirectAlertPolicyChanged;
        inbox.TransferChanged -= OnDirectFileTransferChanged;
        inbox.IncomingMessage -= OnDirectMessage;
        _pending.Clear();
        _callRinger?.Dispose();
    }
}
