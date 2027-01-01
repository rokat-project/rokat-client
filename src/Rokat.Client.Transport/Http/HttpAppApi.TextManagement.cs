namespace Rokat.Client.Transport.Http;

/// <summary>Implements the channel and role management endpoints exposed by <see cref="HttpAppApi"/>.</summary>
public sealed partial class HttpAppApi
{
    public Task DeleteChannelAsync(Uri server, string token, Guid channelId, DeleteChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.DeleteChannelAsync(channelId, request, ct), cancellationToken);
    }

    public Task DeleteTemporaryRoomAsync(Uri server, string token, Guid channelId,
        DeleteTemporaryRoomRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.DeleteApiV1ChannelsChannelIdGuidTemporaryAsync(channelId, request, ct),
            cancellationToken);
    }

    public Task<PermissionSnapshot> GetPermissionsAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.GetApiV1ChannelsChannelIdGuidPermissionsAsync(channelId, ct), cancellationToken);
    }

    public Task<ChannelParticipantsResponse> GetParticipantsAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.GetApiV1ChannelsChannelIdGuidParticipantsAsync(channelId, ct), cancellationToken);
    }

    public Task<IReadOnlyList<RoleDto>> GetInitialAccessRolesAsync(Uri server, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.GetApiV1ChannelsAccessRolesAsync(ct), cancellationToken);
    }

    public Task<ChannelAccessResponse> GetAccessAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.GetApiV1ChannelsChannelIdGuidAccessAsync(channelId, ct), cancellationToken);
    }

    public Task<ChannelMutationResult> CreateChannelAsync(Uri server, string token, CreateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.PostApiV1ChannelsAsync(request, ct), cancellationToken);
    }

    public Task<ChannelMutationResult> UpdateChannelAsync(Uri server, string token, UpdateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.PutApiV1ChannelsChannelIdGuidAsync(request.ChannelId, request, ct),
            cancellationToken);
    }

    public Task<ChannelMutationResult> ArchiveChannelAsync(Uri server, string token, ArchiveChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.PostApiV1ChannelsChannelIdGuidArchiveAsync(request.ChannelId, request, ct),
            cancellationToken);
    }

    public Task<ChannelMutationResult> RestoreChannelAsync(Uri server, string token, RestoreChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.PostApiV1ChannelsChannelIdGuidRestoreAsync(request.ChannelId, request, ct),
            cancellationToken);
    }

    public Task<ChannelRoleOverwriteDto> SetOverwriteAsync(Uri server, string token,
        UpsertChannelRoleOverwriteRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.PutApiV1ChannelsChannelIdGuidOverwritesRoleIdGuidAsync(request.ChannelId,
                request.RoleId, request, ct), cancellationToken);
    }

    public Task DeleteOverwriteAsync(Uri server, string token, DeleteChannelRoleOverwriteRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.DeleteApiV1ChannelsChannelIdGuidOverwritesRoleIdGuidAsync(request.ChannelId,
                request.RoleId, request, ct), cancellationToken);
    }
}
