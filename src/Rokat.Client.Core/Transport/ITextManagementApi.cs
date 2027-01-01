namespace Rokat.Client.Core.Transport;

/// <summary>Exposes channel management, role overrides and private presence snapshots.</summary>
public interface ITextManagementApi : IChannelDraftApi, IChannelDeletionApi
{
    Task DeleteTemporaryRoomAsync(Uri server, string token, Guid channelId, DeleteTemporaryRoomRequest request,
        CancellationToken cancellationToken = default);

    Task<VoiceChannelSettingsDto> GetVoiceChannelSettingsAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<VoiceChannelSettingsDto> UpdateVoiceChannelSettingsAsync(Uri server, string token, Guid channelId,
        UpdateVoiceChannelSettingsRequest request, CancellationToken cancellationToken = default);

    Task<ChannelParticipantsResponse> GetParticipantsAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<ChannelAccessResponse> GetAccessAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> CreateChannelAsync(Uri server, string token, CreateChannelRequest request,
        CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> UpdateChannelAsync(Uri server, string token, UpdateChannelRequest request,
        CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> ArchiveChannelAsync(Uri server, string token, ArchiveChannelRequest request,
        CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> RestoreChannelAsync(Uri server, string token, RestoreChannelRequest request,
        CancellationToken cancellationToken = default);

    Task<ChannelRoleOverwriteDto> SetOverwriteAsync(Uri server, string token, UpsertChannelRoleOverwriteRequest request,
        CancellationToken cancellationToken = default);

    Task DeleteOverwriteAsync(Uri server, string token, DeleteChannelRoleOverwriteRequest request,
        CancellationToken cancellationToken = default);
}
