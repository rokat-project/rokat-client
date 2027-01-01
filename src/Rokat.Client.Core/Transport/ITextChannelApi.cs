namespace Rokat.Client.Core.Transport;

/// <summary>Provides typed bootstrap, history, replay, and message operations for persistent text channels.</summary>
public interface ITextChannelApi
{
    Task<IReadOnlyList<ProfileReadPositionDto>> GetProfileReadPositionsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ProfileReadPositionDto>>([]);

    Task<ProfileReadPositionDto> UpdateProfileReadPositionAsync(Uri serverAddress, string accessToken,
        UpdateProfileReadPositionRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProfileReadPositionDto(request.ScopeId, request.Sequence));

    Task<IReadOnlyList<ProfileChannelPreferenceDto>> GetProfileChannelPreferencesAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProfileChannelPreferenceDto>>([]);

    Task<ProfileChannelPreferenceDto> UpdateProfileChannelPreferenceAsync(Uri serverAddress, string accessToken,
        UpdateProfileChannelPreferenceRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProfileChannelPreferenceDto(request.ScopeId, request.IsMuted));

    Task<DeviceNotificationMode> UpdateDeviceNotificationModeAsync(Uri serverAddress, string accessToken,
        UpdateDeviceNotificationModeRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(request.Mode);

    Task<DeviceListResponse> GetDevicesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new DeviceListResponse([]));

    Task RenameDeviceAsync(Uri serverAddress, string accessToken, Guid deviceId, RenameDeviceRequest request,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task DisconnectDeviceAsync(Uri serverAddress, string accessToken, Guid deviceId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task DisconnectOtherDevicesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task<MessageDto> GetMessageAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default);

    Task<SendMessageResult> CreatePollAsync(Uri serverAddress, string accessToken, CreatePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollDto> VotePollAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        VotePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollDto> ClosePollAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        ClosePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollVotersResponse> GetPollVotersAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        Guid optionId,
        int offset = 0, int limit = 50, CancellationToken cancellationToken = default);

    Task<PinnedMessagesResponse> GetPinsAsync(Uri serverAddress, string accessToken, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<PinnedMessagesResponse> SetPinAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        SetMessagePinRequest request,
        CancellationToken cancellationToken = default);

    Task<BootstrapResponse> GetBootstrapAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<HistoryResponse> GetHistoryAsync(Uri serverAddress, string accessToken, Guid channelId,
        long? before = null, int? limit = null, CancellationToken cancellationToken = default);

    Task<HistoryResponse> GetNewerHistoryAsync(Uri serverAddress, string accessToken, Guid channelId,
        long after, int? limit = null, CancellationToken cancellationToken = default);

    Task<EventReplayResponse> GetEventsAsync(Uri serverAddress, string accessToken, Guid channelId,
        long after = 0, int? limit = null, CancellationToken cancellationToken = default);
}

/// <summary>Optional HTTP path for sends independent of a busy realtime connection.</summary>
public interface ITextMessageApi
{
    Task<SendMessageResult> SendMessageAsync(Uri serverAddress, string accessToken,
        SendMessageRequest request, CancellationToken cancellationToken = default);
}
