namespace Rokat.Client.Core.Transport;

/// <summary>Exposes permission-scoped member actions using distinct profile and owner credentials.</summary>
public interface IMemberModerationApi
{
    Task<MemberModerationContextDto> GetMemberModerationAsync(Uri address, string token, Guid userId,
        bool administrator, CancellationToken cancellationToken = default);

    Task KickMemberAsync(Uri address, string token, Guid userId, MemberKickRequest request,
        bool administrator, CancellationToken cancellationToken = default);

    Task RemoveMemberAsync(Uri address, string token, Guid userId, RemoveMemberRequest request,
        CancellationToken cancellationToken = default);

    Task BanMemberAsync(Uri address, string token, Guid userId, MemberBanRequest request,
        bool administrator, CancellationToken cancellationToken = default);

    Task MoveMemberAsync(Uri address, string token, Guid userId, MoveMemberVoiceRequest request,
        bool administrator, CancellationToken cancellationToken = default);

    Task SetMemberMicrophoneAsync(Uri address, string token, Guid userId, MemberMicrophoneRequest request,
        bool administrator, CancellationToken cancellationToken = default);
}
