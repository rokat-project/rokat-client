namespace Rokat.Client.Core.Text;

public sealed record TextNotification(
    TextContextKey Context,
    Guid ChannelId,
    string ServerName,
    string ChannelName,
    string AuthorName,
    string Preview,
    bool IsDirectMessage = false,
    Guid? MessageId = null);

public sealed record TextNotificationActivation(TextContextKey Context, Guid ChannelId, bool IsDirectMessage = false);

/// <summary>Displays desktop notifications and exposes explicit user activation without stealing focus on display.</summary>
public interface INotificationService
{
    event Action<TextNotificationActivation>? Activated;
    Task ShowAsync(TextNotification notification, CancellationToken cancellationToken = default);
    Task CancelAsync(TextContextKey context, Guid? channelId = null, CancellationToken cancellationToken = default);

    void SetDoNotDisturb(bool enabled)
    {
    }
}
