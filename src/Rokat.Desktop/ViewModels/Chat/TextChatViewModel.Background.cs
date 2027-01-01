using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns completion of typing and notification work until the server chat has finished closing.</summary>
public sealed partial class TextChatViewModel
{
    private readonly BackgroundOperationScope _backgroundOperations = new();
    private CancellationTokenSource? _typingDelay;

    private void StartBackgroundOperation(Func<Task> operation) =>
        _backgroundOperations.Start(operation, _lifetimeToken,
            error => _logger.WriteSafeFailure(error, "TextChatBackground"));

    private void CancelPendingTyping()
    {
        lock (_backgroundOperations.Gate)
        {
            _typingDelay?.Cancel();
            _typingDelay = null;
        }
    }

    private void ScheduleTyping(string value)
    {
        lock (_backgroundOperations.Gate)
        {
            CancelPendingTyping();
            var channel = SelectedChat;
            if (_lifetimeToken.IsCancellationRequested || !CanComposeInChannel(channel)) return;
            var source = _typingDelay = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
            var token = source.Token;
            StartBackgroundOperation(() =>
                SendTypingAfterDelayAsync(channel, !string.IsNullOrWhiteSpace(value), source, token));
        }
    }

    private async Task SendTypingAfterDelayAsync(ChannelSummary channel, bool isTyping,
        CancellationTokenSource source, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350), token).ConfigureAwait(false);
            // Coordinator events can hold their scope gate while registering notification
            // work. Read its state before taking our completion gate to avoid lock inversion.
            var readable = _coordinator.IsChannelReadable(channel.Id);
            Task send;
            lock (_backgroundOperations.Gate)
            {
                var current = SelectedSummary;
                if (token.IsCancellationRequested || !ReferenceEquals(_typingDelay, source) ||
                    !CanComposeInChannel(current) ||
                    current.Id != channel.Id || current.Version != channel.Version || !readable) return;
                send = _coordinator.SendTypingAsync(channel.Id, isTyping, token);
            }

            await send.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "TypingPresence", LogEventLevel.Debug);
        }
        finally
        {
            lock (_backgroundOperations.Gate)
            {
                if (ReferenceEquals(_typingDelay, source)) _typingDelay = null;
                source.Dispose();
            }
        }
    }

    private void OnDeliveryNotificationRequested(TextChannelCoordinator coordinator, TextNotificationRequest request)
    {
        StartBackgroundOperation(() => DeliverNotificationAsync(coordinator, request));
    }

    private async Task DeliverNotificationAsync(TextChannelCoordinator coordinator, TextNotificationRequest request)
    {
        if (_doNotDisturb) return;
        var deliveries = new List<Task>();
        var message = request.Message;
        if (_notificationService is not null)
            deliveries.Add(DeliverAsync(() => _notificationService.ShowAsync(new TextNotification(ContextKey,
                    message.ChannelId,
                    SessionContext.ServerName,
                    coordinator.Channels.FirstOrDefault(x => x.Id == message.ChannelId)?.Name ?? string.Empty,
                    message.AuthorDisplayName,
                    (message.UseMarkdown
                        ? SafeMarkdownRenderer.ToPlainText(message.Content)
                        : message.Content ?? string.Empty)
                    .Replace('\n', ' ').Replace('\r', ' ')),
                _lifetimeToken)));
        if (_notificationSound is not null)
            deliveries.Add(DeliverAsync(() => _notificationSound.PlayNotificationAsync(request.Sound, _lifetimeToken)));
        await Task.WhenAll(deliveries).ConfigureAwait(false);
    }

    private void CancelChannelNotifications(Guid channel)
    {
        if (_notificationService is not null)
            StartBackgroundOperation(() =>
                DeliverAsync(() => _notificationService.CancelAsync(ContextKey, channel, _lifetimeToken)));
    }

    private async Task DeliverAsync(Func<Task> delivery)
    {
        try
        {
            await delivery().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SystemTextNotification", LogEventLevel.Debug);
        }
    }
}
