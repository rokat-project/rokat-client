namespace Rokat.Client.Core.Transport;

/// <summary>Authorizes voice admission, observes server presence and performs authenticated moderation.</summary>
public interface IMediaSessionApi
{
    Task<CreateTemporaryRoomResponse> CreateTemporaryRoomAsync(Uri serverAddress, string accessToken,
        CreateTemporaryRoomRequest request, CancellationToken cancellationToken = default);

    Task<VoicePresenceResponse> GetVoicePresenceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<VoicePresenceRevisionsResponse> GetVoicePresenceRevisionsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<MediaSessionGrantResponse> EnterMediaSessionAsync(Uri serverAddress, string accessToken,
        EnterMediaSessionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Renews or replaces this login's prior admission without transferring another device's voice.</summary>
    Task<MediaSessionGrantResponse> RecoverMediaSessionAsync(Uri serverAddress, string accessToken,
        Guid channelId, Guid previousSessionId, CancellationToken cancellationToken = default);

    Task<MediaSessionStatusResponse> GetMediaSessionStatusAsync(Uri serverAddress, string accessToken,
        Guid sessionId, CancellationToken cancellationToken = default);

    Task<CurrentMediaSessionResponse?> GetCurrentMediaSessionAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) => Task.FromResult<CurrentMediaSessionResponse?>(null);

    Task LeaveMediaSessionAsync(Uri serverAddress, string accessToken, LeaveMediaSessionRequest request,
        CancellationToken cancellationToken = default);

    Task UpdateVoiceOutputStateAsync(Uri serverAddress, string accessToken, Guid sessionId,
        UpdateVoiceOutputStateRequest request, CancellationToken cancellationToken = default);

    Task<MediaSessionGrantResponse> AuthorizeScreenShareAsync(Uri serverAddress, string accessToken, Guid sessionId,
        AuthorizeScreenShareRequest request, CancellationToken cancellationToken = default);

    Task<MediaSessionGrantResponse> StopScreenShareAsync(Uri serverAddress, string accessToken, Guid sessionId,
        StopScreenShareRequest request, CancellationToken cancellationToken = default);

    Task<VoiceChannelStateResponse> GetVoiceChannelStateAsync(Uri serverAddress, string accessToken,
        Guid channelId, CancellationToken cancellationToken = default);

    /// <summary>Reads voice state for the playback report owner, which records failures after coalescing retries.</summary>
    Task<VoiceChannelStateResponse> GetVoiceChannelStateForPlaybackReportAsync(Uri serverAddress, string accessToken,
        Guid channelId, CancellationToken cancellationToken = default) =>
        GetVoiceChannelStateAsync(serverAddress, accessToken, channelId, cancellationToken);

    Task<VoiceModerationResponse> ModerateVoiceAsync(Uri serverAddress, string accessToken,
        ModerateVoiceRequest request, CancellationToken cancellationToken = default);
}
