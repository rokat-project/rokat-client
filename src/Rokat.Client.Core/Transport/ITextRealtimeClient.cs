using Rokat.Contracts;

namespace Rokat.Client.Core.Transport;

/// <summary>Provides authenticated SignalR commands and events for one text connection.</summary>
public interface ITextRealtimeClient : IAsyncDisposable
{
    event Action? BotProposalsChanged
    {
        add { }
        remove { }
    }

    event Func<BotInteractionChangedNotice, Task>? BotInteractionChanged
    {
        add { }
        remove { }
    }

    event Func<ChannelEventDto, Task>? EventReceived;
    event Func<TypingEvent, Task>? TypingReceived;
    event Func<VoicePresenceChanged, Task>? VoicePresenceChanged;
    event Func<ProfileChanged, Task>? ProfileChanged;
    event Func<MemberPresenceChanged, Task>? MemberPresenceChanged;

    event Func<QuickNotificationReceived, Task>? QuickNotificationReceived
    {
        add { }
        remove { }
    }

    event Func<MemberModerationNotice, Task>? MemberModerationNoticeReceived
    {
        add { }
        remove { }
    }

    event Func<AutoModChangedNotice, Task>? AutoModChanged
    {
        add { }
        remove { }
    }

    event Func<AutoModSettingsDto, Task>? AutoModSettingsChanged
    {
        add { }
        remove { }
    }

    event Func<MemberTimeoutDto, Task>? MemberTimeoutChanged
    {
        add { }
        remove { }
    }

    event Func<GameActivityChanged, Task>? GameActivityChanged
    {
        add { }
        remove { }
    }

    event Func<ServerInfoResponse, Task>? ServerInfoChanged;
    event Func<ChannelParticipantChanged, Task>? ChannelParticipantChanged;
    event Func<ServerMediaQualityDto, Task>? MediaQualityChanged;

    event Func<AfkSettingsDto, Task>? AfkSettingsChanged
    {
        add { }
        remove { }
    }

    event Func<ProfileSettingsChangedNotice, Task>? ProfileSettingsChanged
    {
        add { }
        remove { }
    }

    Task<AfkStateResponse> ReportActivityAsync(ReportActivityRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Reports transport state. The coordinator owns reconnects and completes recovery after ConnectAsync.</summary>
    event Action<bool>? ConnectionStateChanged;

    /// <summary>Raised when the server permanently revokes the authenticated session.</summary>
    event Action<string?>? SessionRevoked;

    Task ConnectAsync(Uri serverAddress, string accessToken, CancellationToken cancellationToken = default);
    Task<SubscriptionResult> SubscribeChannelAsync(SubscribeChannelRequest request,
        CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<SubscriptionResult>> SubscribeChannelsAsync(IReadOnlyList<SubscribeChannelRequest> requests,
        CancellationToken cancellationToken = default)
    {
        return await Task.WhenAll(requests.Select(request => SubscribeChannelAsync(request, cancellationToken)))
            .ConfigureAwait(false);
    }

    Task UnsubscribeChannelAsync(UnsubscribeChannelRequest request, CancellationToken cancellationToken = default);
    Task<SendMessageResult> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken = default);
    Task<MessageDto> EditMessageAsync(EditMessageRequest request, CancellationToken cancellationToken = default);
    Task<MessageDto> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken cancellationToken = default);

    Task<ReactionMutationResult> AddReactionAsync(Guid channelId, Guid messageId, ReactionRequest request,
        CancellationToken cancellationToken = default);

    Task<ReactionMutationResult> RemoveReactionAsync(Guid channelId, Guid messageId, ReactionRequest request,
        CancellationToken cancellationToken = default);

    Task SendTypingAsync(TypingRequest request, CancellationToken cancellationToken = default);

    Task SendQuickNotificationAsync(QuickNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    Task SetGameActivityAsync(UpdateGameActivityRequest request, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    Task HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<ChannelHeartbeatStatus>> HeartbeatChannelsAsync(IReadOnlyList<Guid> channelIds,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ChannelHeartbeatStatus>();
        foreach (var id in channelIds)
            try
            {
                await HeartbeatAsync(new HeartbeatRequest(Guid.NewGuid(), id), cancellationToken).ConfigureAwait(false);
                results.Add(new ChannelHeartbeatStatus(id));
            }
            catch (AppApiException exception) when (exception.ServerCode is not null)
            {
                results.Add(new ChannelHeartbeatStatus(id, exception.ServerCode));
            }

        return results;
    }
}
