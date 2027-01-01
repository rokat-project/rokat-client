namespace Rokat.Client.Core.Transport;

/// <summary>Provides typed administrator operations for a self-hosted Rokat server.</summary>
public interface IAdministrationApi : IChannelDraftApi, IChannelDeletionApi
{
    Task<AdministrationAccessDto> GetAdministrationAccessAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoleDto>> GetAdminChannelRolesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<AdminParticipantPageDto> GetAdminParticipantsAsync(Uri serverAddress, string accessToken,
        int page = 1, string? search = null, CancellationToken cancellationToken = default);

    Task<ConnectionLinkPageDto> GetConnectionLinksAsync(Uri serverAddress, string accessToken,
        int page, CancellationToken cancellationToken = default);

    Task<TrackedConnectionLinkDto> CreateConnectionLinkAsync(Uri serverAddress, string accessToken,
        CreateConnectionLinkRequest request, CancellationToken cancellationToken = default);

    Task RevokeConnectionLinkAsync(Uri serverAddress, string accessToken, Guid id,
        RevokeConnectionLinkRequest request, CancellationToken cancellationToken = default);

    Task KickAdminProfileAsync(Uri serverAddress, string accessToken, ProfileKickRequest request,
        CancellationToken cancellationToken = default);

    Task<AdminLogsResponse> GetAdminLogsAsync(Uri serverAddress, string accessToken, long after = 0,
        Guid? streamId = null, CancellationToken cancellationToken = default);

    Task<AdminStoragePageDto> GetAdminStorageAsync(Uri serverAddress, string accessToken, string category,
        int page = 0, CancellationToken cancellationToken = default);

    Task ClearAdminStorageAsync(Uri serverAddress, string accessToken, string category,
        CancellationToken cancellationToken = default);

    Task<ServerInfoResponse> GetServerInfoAsync(Uri serverAddress, CancellationToken cancellationToken = default);

    Task<NetworkSettingsDto> GetNetworkSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<NetworkSettingsDto> GetNetworkQuotaSummaryAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<NetworkSettingsDto> UpdateNetworkSettingsAsync(Uri serverAddress, string accessToken,
        UpdateNetworkSettingsRequest request, CancellationToken cancellationToken = default);

    Task<ConnectionLinkResponse> GetConnectionLinkAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task ChangeServerPasswordAsync(Uri serverAddress, string accessToken,
        ServerPasswordChangeRequest request, CancellationToken cancellationToken = default);

    Task ChangeServerNameAsync(Uri serverAddress, string accessToken,
        ServerNameChangeRequest request, CancellationToken cancellationToken = default);

    Task<DataStorageSettingsDto> GetDataStorageSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<DataStorageSettingsDto> UpdateDataStorageSettingsAsync(Uri serverAddress, string accessToken,
        UpdateDataStorageSettingsRequest request, CancellationToken cancellationToken = default);

    Task CompactSqliteAsync(Uri serverAddress, string accessToken,
        CompactSqliteRequest request, CancellationToken cancellationToken = default);

    Task<MessageCleanupResponse> ClearOldMessagesAsync(Uri serverAddress, string accessToken,
        MessageCleanupRequest request, CancellationToken cancellationToken = default);

    Task<ServerStartTextChannelResponse> ChangeStartTextChannelAsync(Uri serverAddress, string accessToken,
        ServerStartTextChannelChangeRequest request, CancellationToken cancellationToken = default);

    Task<Contracts.ChannelAnnouncementResultDto> SetChannelAnnouncementAsync(Uri serverAddress,
        string accessToken, Guid channelId, Contracts.ChannelAnnouncementSettingsDto request,
        CancellationToken cancellationToken = default);

    Task<ServerAppearanceDto> GetAdminAppearanceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ServerBannerSourceDto> GetAdminBannerSourceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ServerCoverSourceDto> GetAdminCoverSourceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ServerAppearanceDto> PublishAdminAppearanceAsync(Uri serverAddress, string accessToken,
        ServerAppearancePublishRequest request, CancellationToken cancellationToken = default);

    Task<ServerMediaQualityDto> GetAdminMediaQualityAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ServerMediaQualityDto> UpdateAdminMediaQualityAsync(Uri serverAddress, string accessToken,
        UpdateServerMediaQualityRequest request, CancellationToken cancellationToken = default);

    Task<AdminRuntimeSettingsDto> GetAdminRuntimeSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<AdminRuntimeSettingsDto> UpdateAdminRuntimeSettingsAsync(Uri serverAddress, string accessToken,
        UpdateAdminRuntimeSettingsRequest request, CancellationToken cancellationToken = default);

    Task<AfkSettingsDto> GetAdminAfkSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<AfkSettingsDto> UpdateAdminAfkSettingsAsync(Uri serverAddress, string accessToken,
        UpdateAfkSettingsRequest request, CancellationToken cancellationToken = default);

    Task<AdministrationSnapshotDto> GetAdministrationSnapshotAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<AdministrationUserDto> GetAdminRoleAssignmentTargetAsync(Uri serverAddress, string accessToken, Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoleDto>> GetAdminRolesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<RoleDto> CreateAdminRoleAsync(Uri serverAddress, string accessToken,
        CreateRoleRequest request, CancellationToken cancellationToken = default);

    Task<RoleDto> UpdateAdminRoleAsync(Uri serverAddress, string accessToken,
        UpdateRoleRequest request, CancellationToken cancellationToken = default);

    Task DeleteAdminRoleAsync(Uri serverAddress, string accessToken,
        DeleteRoleRequest request, CancellationToken cancellationToken = default);

    Task SetAdminRoleAssignmentAsync(Uri serverAddress, string accessToken,
        SetRoleAssignmentRequest request, CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> CreateAdminChannelAsync(Uri serverAddress, string accessToken,
        CreateChannelRequest request, CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> CreateAnnouncementChannelAsync(Uri serverAddress, string accessToken,
        CreateChannelRequest request, CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> UpdateAdminChannelAsync(Uri serverAddress, string accessToken,
        UpdateChannelRequest request, CancellationToken cancellationToken = default);

    Task DeleteAdminTemporaryRoomAsync(Uri serverAddress, string accessToken, Guid channelId,
        DeleteTemporaryRoomRequest request, CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> ArchiveAdminChannelAsync(Uri serverAddress, string accessToken,
        ArchiveChannelRequest request, CancellationToken cancellationToken = default);

    Task<ChannelMutationResult> RestoreAdminChannelAsync(Uri serverAddress, string accessToken,
        RestoreChannelRequest request, CancellationToken cancellationToken = default);

    Task<ChannelRoleOverwriteDto> UpsertAdminChannelOverwriteAsync(Uri serverAddress, string accessToken,
        UpsertChannelRoleOverwriteRequest request, CancellationToken cancellationToken = default);

    Task DeleteAdminChannelOverwriteAsync(Uri serverAddress, string accessToken,
        DeleteChannelRoleOverwriteRequest request, CancellationToken cancellationToken = default);

    Task<VoiceChannelSettingsDto> UpdateAdminVoiceSettingsAsync(Uri serverAddress, string accessToken,
        Guid channelId, UpdateVoiceChannelSettingsRequest request, CancellationToken cancellationToken = default);

    Task<VoiceChannelStateResponse> GetAdminVoiceStateAsync(Uri serverAddress, string accessToken,
        Guid channelId, CancellationToken cancellationToken = default);

    Task<VoiceModerationResponse> ModerateAdminVoiceAsync(Uri serverAddress, string accessToken,
        ModerateVoiceRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BanDto>> GetAdminBansAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<BanDto> CreateAdminBanAsync(Uri serverAddress, string accessToken,
        CreateBanRequest request, CancellationToken cancellationToken = default);

    Task<BanDto> RevokeAdminBanAsync(Uri serverAddress, string accessToken,
        Guid banId, RevokeBanRequest request, CancellationToken cancellationToken = default);

    Task<ParticipantTechnicalInfoDto> GetAdminParticipantTechnicalInfoAsync(Uri serverAddress, string accessToken,
        Guid userId, CancellationToken cancellationToken = default);

    Task<FileStorageUsageDto> GetAdminFileSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<FileStorageUsageDto> UpdateAdminFileSettingsAsync(Uri serverAddress, string accessToken,
        UpdateFileStorageSettingsRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileUploadStatusDto>> GetAdminFileUploadsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task CancelAdminFileUploadAsync(Uri serverAddress, string accessToken,
        Guid uploadId, CancellationToken cancellationToken = default);

    Task<ServerMetricsCurrentResponse> GetAdminMetricsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ServerMetricsCurrentResponse> UpdateAdminMetricsCollectionAsync(Uri serverAddress, string accessToken,
        UpdateServerMetricsCollectionRequest request, CancellationToken cancellationToken = default);

    Task<ServerMetricsPageResponse> GetAdminMetricsHistoryAsync(Uri serverAddress, string accessToken,
        long after = 0, int limit = 1000, Guid? processInstanceId = null,
        CancellationToken cancellationToken = default);

    Task<ServerMetricsPageResponse> ExportAdminMetricsAsync(Uri serverAddress, string accessToken,
        long after = 0, int limit = 1000, Guid? processInstanceId = null,
        CancellationToken cancellationToken = default);
}
