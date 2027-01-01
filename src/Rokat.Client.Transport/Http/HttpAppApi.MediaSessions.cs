using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Implements bounded authenticated voice admission, presence and moderation over the application HTTP API.</summary>
public sealed partial class HttpAppApi
{
    public async Task<CreateTemporaryRoomResponse> CreateTemporaryRoomAsync(Uri serverAddress, string accessToken,
        CreateTemporaryRoomRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128)
            throw new ArgumentException("A request identity and room name are required.", nameof(request));
        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.PostApiV1ChannelsTemporaryAsync(request, token), cancellationToken)
            .ConfigureAwait(false);
        if (response.Channel is not { IsTemporary: true, Type: ChannelType.Voice, IsArchived: false } channel ||
            channel.Id == Guid.Empty || channel.TemporaryOwnerId is null ||
            string.IsNullOrWhiteSpace(channel.Name) || channel.Name.Length > 128 || response.Grant is null)
            throw new AppApiException(AppApiError.InvalidResponse);
        ValidateMediaGrant(response.Grant, serverAddress);
        return response.Grant.ChannelId != channel.Id
            ? throw new AppApiException(AppApiError.InvalidResponse)
            : response;
    }

    public async Task<VoicePresenceResponse> GetVoicePresenceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1VoicePresenceAsync(token), cancellationToken,
            MaximumTextHistoryResponseBytes).ConfigureAwait(false);
        ValidatePresenceChannels(snapshot.Channels, static channel =>
            IsVoicePresenceChannelValid(channel) ? (channel.ChannelId, channel.Epoch) : null);
        return snapshot;
    }

    public async Task<VoicePresenceRevisionsResponse> GetVoicePresenceRevisionsAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default)
    {
        var result = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1VoicePresenceRevisionsAsync(token), cancellationToken,
            MaximumTextHistoryResponseBytes).ConfigureAwait(false);
        ValidatePresenceChannels(result.Channels, static channel =>
            channel is { Revision: > 0 } && channel.ChannelId != Guid.Empty && channel.Epoch != Guid.Empty
                ? (channel.ChannelId, channel.Epoch)
                : null);
        return result;
    }

    private static void ValidatePresenceChannels<T>(IReadOnlyList<T>? channels,
        Func<T, (Guid ChannelId, Guid Epoch)?> readValidIdentity)
    {
        if (channels is null) throw new AppApiException(AppApiError.InvalidResponse);
        if (channels.Count == 0) return;

        var first = readValidIdentity(channels[0]) ?? throw new AppApiException(AppApiError.InvalidResponse);
        if (channels.Count == 1) return;

        var channelIds = new HashSet<Guid> { first.ChannelId };
        for (var index = 1; index < channels.Count; index++)
            if (readValidIdentity(channels[index]) is not { } identity || identity.Epoch != first.Epoch ||
                !channelIds.Add(identity.ChannelId))
                throw new AppApiException(AppApiError.InvalidResponse);
    }

    internal static bool IsVoicePresenceChannelValid(VoiceChannelPresenceDto? channel)
    {
        return channel is not null && channel.ChannelId != Guid.Empty && channel.RoomId is not { Length: 0 } &&
               !string.IsNullOrWhiteSpace(channel.State) && channel is { ActiveCount: >= 0, MaxParticipants: not <= 0 } &&
               channel.Epoch != Guid.Empty && channel.Revision > 0 && AreVoiceParticipantsValid(channel.Participants);
    }

    private static bool AreVoiceParticipantsValid(IReadOnlyList<VoiceParticipantResponse>? participants)
    {
        if (participants is null or { Count: > 10_000 }) return false;
        switch (participants.Count)
        {
            case 0:
                return true;
            case 1:
                return IsVoiceParticipantValid(participants[0]);
        }

        var sessions = new HashSet<Guid>(participants.Count);
        return participants.All(participant => IsVoiceParticipantValid(participant) && sessions.Add(participant.SessionId));
    }

    private static bool IsVoiceParticipantValid(VoiceParticipantResponse? participant)
    {
        return participant is not null && participant.UserId != Guid.Empty && participant.SessionId != Guid.Empty &&
               !string.IsNullOrWhiteSpace(participant.DisplayName) && participant.DisplayName.Length <= 128 &&
               !string.IsNullOrWhiteSpace(participant.Identity) && participant.AvatarVersion >= 0 &&
               (participant.WatchingScreenIdentity is null ||
                (!string.IsNullOrWhiteSpace(participant.WatchingScreenIdentity) &&
                 participant.WatchingScreenIdentity.Length <= 256)) &&
               participant.MicState is "muted" or "active" or "unpublished" or "unknown" &&
               participant.PublishedSources is not null && participant.PublishedSources.All(source =>
                   source is "microphone" or "camera" or "screen_share" or "screen_share_audio");
    }

    public Task<MediaSessionGrantResponse> EnterMediaSessionAsync(Uri serverAddress, string accessToken,
        EnterMediaSessionRequest request, CancellationToken cancellationToken = default) =>
        EnterMediaSessionCoreAsync(serverAddress, accessToken, request, null, cancellationToken);

    public Task<MediaSessionGrantResponse> RecoverMediaSessionAsync(Uri serverAddress, string accessToken,
        Guid channelId, Guid previousSessionId, CancellationToken cancellationToken = default)
    {
        if (previousSessionId == Guid.Empty) throw new ArgumentException("A prior admission is required.", nameof(previousSessionId));
        return EnterMediaSessionCoreAsync(serverAddress, accessToken, new EnterMediaSessionRequest(Guid.NewGuid(), channelId),
            previousSessionId, cancellationToken);
    }

    private async Task<MediaSessionGrantResponse> EnterMediaSessionCoreAsync(Uri serverAddress, string accessToken,
        EnterMediaSessionRequest request, Guid? recoverFromSessionId, CancellationToken cancellationToken)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, request.ChannelId);
        if (request.ExpectedExistingSessionId == Guid.Empty)
            throw new ArgumentException("A media transfer must target the session explicitly shown to the user.",
                nameof(request));
        var grant = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) =>
                client.PostApiV1ChannelsChannelIdGuidMediaSessionAsync(request.ChannelId, request, recoverFromSessionId, token),
            cancellationToken).ConfigureAwait(false);
        ValidateMediaGrant(grant, serverAddress);
        return grant.ChannelId != request.ChannelId
            ? throw new AppApiException(AppApiError.InvalidResponse)
            : grant;
    }

    public async Task<CurrentMediaSessionResponse?> GetCurrentMediaSessionAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default)
    {
        var current = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1MediaSessionsCurrentAsync(token), cancellationToken)
            .ConfigureAwait(false);
        if (current is not null &&
            (current.SessionId == Guid.Empty || current.ChannelId == Guid.Empty || current.DeviceId == Guid.Empty ||
             string.IsNullOrWhiteSpace(current.ChannelName) || current.ChannelName.Length > 256 ||
             string.IsNullOrWhiteSpace(current.DeviceName) || current.DeviceName.Length > 128))
            throw new AppApiException(AppApiError.InvalidResponse);
        return current;
    }

    private static void ValidateMediaGrant(MediaSessionGrantResponse grant, Uri serverAddress)
    {
        if (grant.SessionId == Guid.Empty || grant.ChannelId == Guid.Empty || string.IsNullOrWhiteSpace(grant.RoomId) ||
            string.IsNullOrWhiteSpace(grant.Identity) || grant.Identity.Length > 256 ||
            string.IsNullOrWhiteSpace(grant.RoomName) ||
            grant.RoomName.Length > 256 || string.IsNullOrWhiteSpace(grant.Token) || grant.Token.Length > 16_384 ||
            grant.ExpiresAt <= DateTimeOffset.UnixEpoch || grant.PasswordVersion < 1 ||
            !ClientApplicationAddressPolicy.TryParseSignalingOrigin(grant.ServerUrl,
                serverAddress.Scheme == Uri.UriSchemeHttps, out var mediaOrigin) ||
            (ClientApplicationAddressPolicy.IsLanHost(serverAddress)
                ? !ClientApplicationAddressPolicy.IsLanHost(mediaOrigin) || mediaOrigin.IdnHost != serverAddress.IdnHost
                : !ServerAddressPolicy.IsSupportedHost(mediaOrigin)) ||
            !MediaQualityPolicy.IsMicrophoneBitrate(grant.MicrophoneBitrateKbps) ||
            (grant.AuthorizedScreenShareQuality is { } quality && !MediaQualityPolicy.IsValid(quality)))
            throw new AppApiException(AppApiError.InvalidResponse);
        if (grant.QualityPolicy is { } policy) ValidateMediaQuality(policy);
    }

    public async Task<MediaSessionGrantResponse> AuthorizeScreenShareAsync(Uri serverAddress, string accessToken,
        Guid sessionId, AuthorizeScreenShareRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, sessionId);
        if (!MediaQualityPolicy.IsValid(request.Quality))
            throw new ArgumentException("Screen quality is invalid.", nameof(request));
        var grant = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.PostApiV1MediaSessionsSessionIdGuidScreenShareAsync(sessionId, request, token),
            cancellationToken).ConfigureAwait(false);
        ValidateMediaGrant(grant, serverAddress);
        if (grant.SessionId != sessionId || grant.AuthorizedScreenShareQuality != request.Quality ||
            !grant.PublishSources.Contains("screen_share", StringComparer.Ordinal))
            throw new AppApiException(AppApiError.InvalidResponse);
        return grant;
    }

    public async Task<MediaSessionGrantResponse> StopScreenShareAsync(Uri serverAddress, string accessToken,
        Guid sessionId, StopScreenShareRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, sessionId);
        var grant = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.DeleteApiV1MediaSessionsSessionIdGuidScreenShareAsync(sessionId, request, token),
            cancellationToken).ConfigureAwait(false);
        ValidateMediaGrant(grant, serverAddress);
        if (grant.SessionId != sessionId || grant.AuthorizedScreenShareQuality is not null ||
            grant.PublishSources.Any(source => source is "screen_share" or "screen_share_audio"))
            throw new AppApiException(AppApiError.InvalidResponse);
        return grant;
    }

    public async Task<ServerMediaQualityDto> GetMediaQualityAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var policy = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1MediaQualityAsync(token), cancellationToken).ConfigureAwait(false);
        ValidateMediaQuality(policy);
        return policy;
    }

    private static void ValidateMediaQuality(ServerMediaQualityDto policy)
    {
        if (!Enum.IsDefined(policy.MaximumScreenSharePreset) ||
            !MediaQualityPolicy.IsMicrophoneBitrate(policy.MaximumMicrophoneBitrateKbps) || policy.Version < 1)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    public async Task<MediaSessionStatusResponse> GetMediaSessionStatusAsync(Uri serverAddress, string accessToken,
        Guid sessionId, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (sessionId == Guid.Empty) throw new ArgumentException("Media session is required.", nameof(sessionId));
        var status = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.GetApiV1MediaSessionsSessionIdGuidAsync(sessionId, token), cancellationToken)
            .ConfigureAwait(false);
        if (status.SessionId != sessionId || (status.IsCurrent &&
                                              (status.ChannelId == Guid.Empty ||
                                               string.IsNullOrWhiteSpace(status.RoomId))) ||
            status.State is not ("Pending" or "Connected" or "Revoked") ||
            status is { IsCurrent: true } and ({ State: "Revoked" } or { CanReauthorize: true }) ||
            !MediaQualityPolicy.IsMicrophoneBitrate(status.MicrophoneBitrateKbps) ||
            (status.AuthorizedScreenShareQuality is { } quality && !MediaQualityPolicy.IsValid(quality)))
            throw new AppApiException(AppApiError.InvalidResponse);
        if (status.QualityPolicy is { } policy) ValidateMediaQuality(policy);
        return status;
    }

    public async Task LeaveMediaSessionAsync(Uri serverAddress, string accessToken, LeaveMediaSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, request.SessionId);
        await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.DeleteApiV1MediaSessionsSessionIdGuidAsync(request.SessionId, request, token),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateVoiceOutputStateAsync(Uri serverAddress, string accessToken, Guid sessionId,
        UpdateVoiceOutputStateRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, sessionId);
        if (request.WatchingScreenIdentity is not null &&
            (string.IsNullOrWhiteSpace(request.WatchingScreenIdentity) || request.WatchingScreenIdentity.Length > 256))
            throw new ArgumentException("A bounded screen publisher identity is required.", nameof(request));
        await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.PutApiV1MediaSessionsSessionIdGuidOutputStateAsync(sessionId, request, token),
            cancellationToken, suppressFailureLogging: true).ConfigureAwait(false);
    }

    public async Task<VoiceChannelStateResponse> GetVoiceChannelStateAsync(Uri serverAddress, string accessToken,
        Guid channelId, CancellationToken cancellationToken = default) =>
        await GetVoiceChannelStateCoreAsync(serverAddress, accessToken, channelId, suppressFailureLogging: false,
            cancellationToken).ConfigureAwait(false);

    public async Task<VoiceChannelStateResponse> GetVoiceChannelStateForPlaybackReportAsync(Uri serverAddress,
        string accessToken, Guid channelId, CancellationToken cancellationToken = default) =>
        await GetVoiceChannelStateCoreAsync(serverAddress, accessToken, channelId, suppressFailureLogging: true,
            cancellationToken).ConfigureAwait(false);

    private async Task<VoiceChannelStateResponse> GetVoiceChannelStateCoreAsync(Uri serverAddress,
        string accessToken, Guid channelId, bool suppressFailureLogging, CancellationToken cancellationToken)
    {
        ValidateAccessToken(accessToken);
        if (channelId == Guid.Empty) throw new ArgumentException("Voice channel is required.", nameof(channelId));
        var state = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1ChannelsChannelIdGuidVoiceStateAsync(channelId, token), cancellationToken,
            MaximumTextHistoryResponseBytes, suppressFailureLogging: suppressFailureLogging).ConfigureAwait(false);
        if (state.ChannelId != channelId || state.RoomId is { Length: 0 } || state.Epoch == Guid.Empty ||
            state.Revision <= 0 || string.IsNullOrWhiteSpace(state.State) ||
            state.Restrictions is null or { Count: > 10_000 } || !AreVoiceParticipantsValid(state.Participants) ||
            state.Restrictions.Any(item => !IsVoiceRestrictionValid(item, channelId)))
            throw new AppApiException(AppApiError.InvalidResponse);
        return state;
    }

    public async Task<VoiceModerationResponse> ModerateVoiceAsync(Uri serverAddress, string accessToken,
        ModerateVoiceRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, request.ChannelId);
        if (request.UserId == Guid.Empty || !Enum.IsDefined(request.Action) || !Enum.IsDefined(request.ReentryMode))
            throw new ArgumentException("Voice moderation request is invalid.", nameof(request));
        var result = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.PostApiV1ChannelsChannelIdGuidVoiceModerationAsync(request.ChannelId, request,
                token), cancellationToken).ConfigureAwait(false);
        if (result.Restriction is { } restriction && !IsVoiceRestrictionValid(restriction, request.ChannelId))
            throw new AppApiException(AppApiError.InvalidResponse);
        return result;
    }

    private static bool IsVoiceRestrictionValid(VoiceRestrictionResponse item, Guid channelId)
    {
        return item.Id != Guid.Empty && item.UserId != Guid.Empty && item.ChannelId == channelId &&
               item is { Version: >= 1, DeniedPublishSources: { } sources } && sources.All(source =>
                   source is "microphone" or "camera" or "screen_share" or "screen_share_audio");
    }

    private static void ValidateVoiceIds(Guid requestId, Guid resourceId)
    {
        if (requestId == Guid.Empty || resourceId == Guid.Empty)
            throw new ArgumentException("Voice request identifiers are required.");
    }
}
