using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Administration;

/// <summary>Runs administration operations with the current profile session and server-confirmed permissions.</summary>
public sealed class AdministrationClient(IAdministrationApi api, ServerContextManager contexts, ServerContext context)
{
    private readonly ServerContextKey _key = new(context.InstanceId, context.ServerAddress);
    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private AccessSnapshot? _access;

    public IAdministrationApi Api => api;
    public Uri Address => _key.ServerAddress;
    public bool SupportsNetwork => CurrentContext?.ServerInfo?.Network is not null;
    public Guid? CurrentUserId => CurrentContext?.UserId;

    public bool CanOpenPanel => CurrentAccess is { } access &&
                                (access.IsCreator || access.Permissions.HasFlag(ChannelPermission.OpenAdminPanel));

    public bool HasFullAccess => CanOpenPanel && CurrentAccess?.IsCreator == true;
    public PasswordRemovalVisibilityDto? VisibilityWithoutPassword =>
        CanOpenSection("security") ? CurrentAccess?.VisibilityWithoutPassword : null;

    public bool CanManageRoles => CanOpenPanel && Permissions.HasFlag(ChannelPermission.ManageRoles);
    public bool CanManageAnnouncements => CanOpenPanel && Permissions.HasFlag(ChannelPermission.ManageServerSettings);
    public ChannelPermission Permissions => CurrentAccess?.Permissions ?? ChannelPermission.None;
    public event EventHandler? StateChanged;

    public bool CanOpenSection(string section)
    {
        return CanOpenPanel && (AdministrationAccessPolicy.CanOpen(section, Permissions) || section switch
        {
            "network" => HasFullAccess && SupportsNetwork,
            "general" => AdministrationAccessPolicy.CanOpen("appearance", Permissions) ||
                         AdministrationAccessPolicy.CanOpen("channels", Permissions),
            "connection" => AdministrationAccessPolicy.CanOpen("security", Permissions),
            "runtimeSettings" => AdministrationAccessPolicy.CanOpen("general", Permissions),
            _ => false
        });
    }

    /// <summary>Reads current permissions without creating or renewing a separate administration session.</summary>
    public async Task RefreshAccessAsync(CancellationToken cancellationToken = default)
    {
        await _accessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = RequireCurrentContext();
            var userId = current.UserId;
            var token = current.SessionToken!;
            try
            {
                var access = await api.GetAdministrationAccessAsync(Address, token, cancellationToken)
                    .ConfigureAwait(false);
                if (!IsCurrent(current, userId) || current.SessionToken != token) return;
                var previous = Volatile.Read(ref _access);
                Volatile.Write(ref _access, new AccessSnapshot(current, userId, access));
                if (previous is null || previous.Access != access || previous.UserId != userId ||
                    !ReferenceEquals(previous.Context, current))
                    StateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (AppApiException exception) when (exception.ServerCode is ApiErrorCodes.SessionExpired
                                                        or ApiErrorCodes.SessionRevoked or ApiErrorCodes.Forbidden)
            {
                if (IsCurrent(current, userId) && current.SessionToken == token) ClearAccess();
                throw;
            }
        }
        finally
        {
            _accessGate.Release();
        }
    }

    /// <summary>Uses the latest profile credential; session recovery belongs to the shared connection flow.</summary>
    public async Task<T> ExecuteAsync<T>(Func<IAdministrationApi, Uri, string, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var current = RequireCurrentContext();
        var userId = current.UserId;
        var token = current.SessionToken!;
        try
        {
            var result = await operation(api, Address, token, cancellationToken).ConfigureAwait(false);
            return !IsCurrent(current, userId)
                ? throw new OperationCanceledException("The server profile context has changed.", cancellationToken)
                : result;
        }
        catch (AppApiException exception) when (exception.ServerCode == ApiErrorCodes.Forbidden)
        {
            if (!IsCurrent(current, userId) || current.SessionToken != token) throw;

            try
            {
                // A protected target can reject one action without revoking access to the panel.
                await RefreshAccessAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (AppApiException)
            {
                // Confirmed session failures clear access in RefreshAccessAsync; an unavailable check
                // keeps the last confirmed permissions and the original operation error.
            }

            throw;
        }
        catch (AppApiException exception) when (exception.ServerCode is ApiErrorCodes.SessionExpired
                                                    or ApiErrorCodes.SessionRevoked)
        {
            if (IsCurrent(current, userId) && current.SessionToken == token) ClearAccess();
            throw;
        }
    }

    public async Task ExecuteAsync(Func<IAdministrationApi, Uri, string, CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await ExecuteAsync(async (transport, address, token, ct) =>
        {
            await operation(transport, address, token, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private ServerContext? CurrentContext =>
        contexts.Contexts.FirstOrDefault(entry => entry.Key == _key && entry.IsEnabled)?.Context;

    private AdministrationAccessDto? CurrentAccess => Volatile.Read(ref _access) is { } snapshot &&
                                                      IsCurrent(snapshot.Context, snapshot.UserId)
        ? snapshot.Access
        : null;

    private ServerContext RequireCurrentContext()
    {
        return CurrentContext is { } current && HasSession(current)
            ? current
            : throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionExpired);
    }

    private bool IsCurrent(ServerContext expected, Guid userId)
    {
        return ReferenceEquals(CurrentContext, expected) && expected.UserId == userId && HasSession(expected);
    }

    private bool HasSession(ServerContext current)
    {
        return current.UserId != Guid.Empty &&
               current is { State: ServerContextState.Connected, Session: { } session } &&
               ((api as IServerClock)?.GetServerUtcNow(Address) is not { } now ||
                now < session.ExpiresAt);
    }

    private void ClearAccess()
    {
        if (Interlocked.Exchange(ref _access, null) is not null) StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed record AccessSnapshot(ServerContext Context, Guid UserId, AdministrationAccessDto Access);
}
