using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports administration settings and moderation with the ordinary profile bearer credential.</summary>
public sealed partial class HttpAppApi
{
    public Task<IReadOnlyList<RoleDto>> GetAdminChannelRolesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminChannelRolesAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdministrationAccessDto> GetAdministrationAccessAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminAccessAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdminParticipantPageDto> GetAdminParticipantsAsync(Uri serverAddress, string accessToken,
        int page = 1, string? search = null, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminParticipantsAsync(page, search, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ConnectionLinkPageDto> GetConnectionLinksAsync(Uri serverAddress, string accessToken,
        int page, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminConnectionLinksAsync(page, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<TrackedConnectionLinkDto> CreateConnectionLinkAsync(Uri serverAddress, string accessToken,
        CreateConnectionLinkRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminConnectionLinksAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task RevokeConnectionLinkAsync(Uri serverAddress, string accessToken, Guid id,
        RevokeConnectionLinkRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminConnectionLinksIdGuidRevokeAsync(id, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task KickAdminProfileAsync(Uri serverAddress, string accessToken, ProfileKickRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminProfilesUserIdGuidKickAsync(request.UserId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdminLogsResponse> GetAdminLogsAsync(Uri serverAddress, string accessToken, long after = 0,
        Guid? streamId = null, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminLogsAsync(Math.Max(0, after), streamId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdminStoragePageDto> GetAdminStorageAsync(Uri serverAddress, string accessToken, string category,
        int page = 0, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminFilesStorageAsync(category, Math.Max(0, page), ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task ClearAdminStorageAsync(Uri serverAddress, string accessToken, string category,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1AdminFilesStorageCategoryAsync(category, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    private const int MaximumAdministrationResponseBytes = 16 * 1024 * 1024;

    public Task ChangeServerNameAsync(Uri serverAddress,
        string accessToken,
        ServerNameChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminServerNameAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<DataStorageSettingsDto> GetDataStorageSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetDataStorageSettingsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<DataStorageSettingsDto> UpdateDataStorageSettingsAsync(Uri serverAddress, string accessToken,
        UpdateDataStorageSettingsRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.UpdateDataStorageSettingsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task CompactSqliteAsync(Uri serverAddress, string accessToken,
        CompactSqliteRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.CompactSqliteAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes, true);
    }

    public async Task<MessageCleanupResponse> ClearOldMessagesAsync(Uri serverAddress, string accessToken,
        MessageCleanupRequest request, CancellationToken cancellationToken = default)
    {
        long messages = 0, attachments = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await InvokeAuthenticatedAsync(serverAddress, accessToken,
                (client, ct) => client.PostApiV1AdminMessageCleanupAsync(request, ct), cancellationToken,
                MaximumAdministrationResponseBytes).ConfigureAwait(false);
            if (batch.DeletedMessages is < 0 or > 32 || batch.DeletedAttachments < 0 ||
                batch is { HasMore: true, DeletedMessages: 0 } ||
                (request.Cutoff is { } cutoff && batch.Cutoff != cutoff))
                throw new AppApiException(AppApiError.InvalidResponse);
            messages += batch.DeletedMessages;
            attachments += batch.DeletedAttachments;
            if (!batch.HasMore) return new MessageCleanupResponse(messages, attachments, batch.Cutoff, false);
            request = request with { Cutoff = batch.Cutoff };
        }
    }

    public Task<ServerStartTextChannelResponse> ChangeStartTextChannelAsync(Uri serverAddress,
        string accessToken,
        ServerStartTextChannelChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminStartTextChannelAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerAppearanceDto> GetAdminAppearanceAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminAppearanceAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerAppearanceDto> PublishAdminAppearanceAsync(Uri serverAddress,
        string accessToken,
        ServerAppearancePublishRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminAppearanceAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerBannerSourceDto> GetAdminBannerSourceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminAppearanceBannerSourceAsync(ct),
            cancellationToken, 12 * 1024 * 1024);
    }

    public Task<ServerCoverSourceDto> GetAdminCoverSourceAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminAppearanceCoverSourceAsync(ct),
            cancellationToken, 12 * 1024 * 1024);
    }

    public Task<ServerMediaQualityDto> GetAdminMediaQualityAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminMediaQualityAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerMediaQualityDto> UpdateAdminMediaQualityAsync(Uri serverAddress,
        string accessToken,
        UpdateServerMediaQualityRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminMediaQualityAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdminRuntimeSettingsDto> GetAdminRuntimeSettingsAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetAdminRuntimeSettingsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdminRuntimeSettingsDto> UpdateAdminRuntimeSettingsAsync(Uri serverAddress,
        string accessToken, UpdateAdminRuntimeSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.UpdateAdminRuntimeSettingsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AfkSettingsDto> GetAdminAfkSettingsAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminAfkAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AfkSettingsDto> UpdateAdminAfkSettingsAsync(Uri serverAddress,
        string accessToken,
        UpdateAfkSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminAfkAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdministrationSnapshotDto> GetAdministrationSnapshotAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminChannelsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<AdministrationUserDto> GetAdminRoleAssignmentTargetAsync(Uri serverAddress, string accessToken,
        Guid userId, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminRoleAssignmentsUserIdGuidAsync(userId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<RoleDto>> GetAdminRolesAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminRolesAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<RoleDto> CreateAdminRoleAsync(Uri serverAddress,
        string accessToken,
        CreateRoleRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminRolesAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<RoleDto> UpdateAdminRoleAsync(Uri serverAddress,
        string accessToken,
        UpdateRoleRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminRolesRoleIdGuidAsync(request.RoleId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task DeleteAdminRoleAsync(Uri serverAddress,
        string accessToken,
        DeleteRoleRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1AdminRolesRoleIdGuidAsync(request.RoleId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task SetAdminRoleAssignmentAsync(Uri serverAddress,
        string accessToken,
        SetRoleAssignmentRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminRoleAssignmentsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ChannelMutationResult> CreateAdminChannelAsync(Uri serverAddress,
        string accessToken,
        CreateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminChannelsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ChannelMutationResult> CreateAnnouncementChannelAsync(Uri serverAddress,
        string accessToken,
        CreateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminChannelsAnnouncementAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ChannelMutationResult> UpdateAdminChannelAsync(Uri serverAddress,
        string accessToken,
        UpdateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminChannelsChannelIdGuidAsync(request.ChannelId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task DeleteAdminTemporaryRoomAsync(Uri serverAddress, string accessToken, Guid channelId,
        DeleteTemporaryRoomRequest request, CancellationToken cancellationToken = default)
    {
        return DeleteTemporaryRoomAsync(serverAddress, accessToken, channelId, request, cancellationToken);
    }

    public Task<ChannelMutationResult> ArchiveAdminChannelAsync(Uri serverAddress,
        string accessToken,
        ArchiveChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminChannelsChannelIdGuidArchiveAsync(request.ChannelId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ChannelMutationResult> RestoreAdminChannelAsync(Uri serverAddress,
        string accessToken,
        RestoreChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminChannelsChannelIdGuidRestoreAsync(request.ChannelId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ChannelRoleOverwriteDto> UpsertAdminChannelOverwriteAsync(Uri serverAddress,
        string accessToken,
        UpsertChannelRoleOverwriteRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminChannelsChannelIdGuidOverwritesRoleIdGuidAsync(request.ChannelId,
                request.RoleId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task DeleteAdminChannelOverwriteAsync(Uri serverAddress,
        string accessToken,
        DeleteChannelRoleOverwriteRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1AdminChannelsChannelIdGuidOverwritesRoleIdGuidAsync(request.ChannelId,
                request.RoleId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<VoiceChannelSettingsDto> UpdateAdminVoiceSettingsAsync(Uri serverAddress,
        string accessToken,
        Guid channelId,
        UpdateVoiceChannelSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminChannelsChannelIdGuidVoiceSettingsAsync(channelId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<VoiceChannelStateResponse> GetAdminVoiceStateAsync(Uri serverAddress,
        string accessToken,
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminChannelsChannelIdGuidVoiceStateAsync(channelId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<VoiceModerationResponse> ModerateAdminVoiceAsync(Uri serverAddress,
        string accessToken,
        ModerateVoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) =>
                client.PostApiV1AdminChannelsChannelIdGuidVoiceModerationAsync(request.ChannelId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<BanDto>> GetAdminBansAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminBansAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BanDto> CreateAdminBanAsync(Uri serverAddress,
        string accessToken,
        CreateBanRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminBansAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<BanDto> RevokeAdminBanAsync(Uri serverAddress,
        string accessToken,
        Guid banId,
        RevokeBanRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AdminBansIdRevokeAsync(banId, request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ParticipantTechnicalInfoDto> GetAdminParticipantTechnicalInfoAsync(Uri serverAddress,
        string accessToken,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetAdminParticipantTechnicalInfoAsync(userId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<FileStorageUsageDto> GetAdminFileSettingsAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminFilesSettingsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<FileStorageUsageDto> UpdateAdminFileSettingsAsync(Uri serverAddress,
        string accessToken,
        UpdateFileStorageSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminFilesSettingsAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<IReadOnlyList<FileUploadStatusDto>> GetAdminFileUploadsAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminFilesUploadsAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task CancelAdminFileUploadAsync(Uri serverAddress,
        string accessToken,
        Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1AdminFilesUploadsUploadIdGuidAsync(uploadId, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerMetricsCurrentResponse> GetAdminMetricsAsync(Uri serverAddress,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminMetricsCurrentAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerMetricsCurrentResponse> UpdateAdminMetricsCollectionAsync(Uri serverAddress,
        string accessToken,
        UpdateServerMetricsCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.UpdateServerMetricsCollectionAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes);
    }

    public Task<ServerMetricsPageResponse> GetAdminMetricsHistoryAsync(Uri serverAddress, string accessToken,
        long after = 0, int limit = 1000, Guid? processInstanceId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateMetricsPage(after, limit);
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminMetricsHistoryAsync(after, limit,
                processInstanceId, ct), cancellationToken,
            MaximumAdministrationResponseBytes);
    }

    public Task<ServerMetricsPageResponse> ExportAdminMetricsAsync(Uri serverAddress, string accessToken,
        long after = 0, int limit = 1000, Guid? processInstanceId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateMetricsPage(after, limit);
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminMetricsExportAsync(after, limit,
                processInstanceId, ct), cancellationToken,
            MaximumAdministrationResponseBytes);
    }

    private static void ValidateMetricsPage(long after, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    }
}
