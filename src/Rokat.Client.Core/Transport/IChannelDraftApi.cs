namespace Rokat.Client.Core.Transport;

/// <summary>Loads the roles available before a channel has an ID.</summary>
public interface IChannelDraftApi
{
    Task<IReadOnlyList<RoleDto>> GetInitialAccessRolesAsync(Uri server, string token,
        CancellationToken cancellationToken = default);
}
