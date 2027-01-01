using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports profile-scoped moderation without sending administrator credentials to public routes.</summary>
public sealed partial class HttpAppApi
{
    public async Task<MemberModerationContextDto> GetMemberModerationAsync(Uri address, string token, Guid userId,
        bool administrator, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(token);
        if (userId == Guid.Empty) throw new ArgumentException("A member is required.");
        var result = await InvokeGeneratedAsync(address, token, (client, ct) => administrator
                ? client.GetApiV1AdminMembersUserIdGuidModerationAsync(userId, ct)
                : client.GetApiV1MembersUserIdGuidModerationAsync(userId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes).ConfigureAwait(false);
        if (result.VoiceRooms is null || result.Destinations is null || result.VoiceRooms.Any(room =>
                room.ChannelId == Guid.Empty || room.AdmissionId == Guid.Empty ||
                string.IsNullOrWhiteSpace(room.Name) ||
                room.MicrophoneRestrictions is null) || result.Destinations.Any(channel =>
                channel.ChannelId == Guid.Empty || string.IsNullOrWhiteSpace(channel.Name)))
            throw new AppApiException(AppApiError.InvalidResponse);
        return result;
    }

    public Task KickMemberAsync(Uri address, string token, Guid userId, MemberKickRequest request,
        bool administrator, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => administrator
            ? client.PostApiV1AdminMembersUserIdGuidKickAsync(userId, request, ct)
            : client.PostApiV1MembersUserIdGuidKickAsync(userId, request, ct), cancellationToken);
    }

    public Task RemoveMemberAsync(Uri address, string token, Guid userId, RemoveMemberRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.PostApiV1AdminMembersUserIdGuidRemoveAsync(userId, request, ct),
            cancellationToken);
    }

    public Task BanMemberAsync(Uri address, string token, Guid userId, MemberBanRequest request,
        bool administrator, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => administrator
            ? client.PostApiV1AdminMembersUserIdGuidBanAsync(userId, request, ct)
            : client.PostApiV1MembersUserIdGuidBanAsync(userId, request, ct), cancellationToken);
    }

    public Task MoveMemberAsync(Uri address, string token, Guid userId, MoveMemberVoiceRequest request,
        bool administrator, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => administrator
            ? client.PostApiV1AdminMembersUserIdGuidMoveAsync(userId, request, ct)
            : client.PostApiV1MembersUserIdGuidMoveAsync(userId, request, ct), cancellationToken);
    }

    public Task SetMemberMicrophoneAsync(Uri address, string token, Guid userId, MemberMicrophoneRequest request,
        bool administrator, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => administrator
            ? client.PostApiV1AdminMembersUserIdGuidMicrophoneAsync(userId, request, ct)
            : client.PostApiV1MembersUserIdGuidMicrophoneAsync(userId, request, ct), cancellationToken);
    }
}
