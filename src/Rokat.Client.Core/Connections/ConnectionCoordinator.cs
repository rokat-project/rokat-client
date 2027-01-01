using System.Collections.Concurrent;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Client.Core.Updates;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Connections;

/// <summary>Coordinates server discovery, user authentication and local context persistence.</summary>
public sealed partial class ConnectionCoordinator(
    IAppApi appApi,
    ITrustedCredentialStore credentialStore,
    IHardwareFingerprintProvider? hardwareFingerprintProvider = null)
{
    private const int RestoreMaximumConcurrency = 4;

    public Func<PresenceStatus>? PresenceProvider { get; set; }

    private readonly SemaphoreSlim _storeGate = new(1, 1);
    private Task _pendingHiddenLogouts = Task.CompletedTask;

    private readonly ConcurrentDictionary<ServerContextKey, ServerContext> _runtimeContexts = new();
    private readonly KeyedOperationGate<Uri> _addressGates = new();

    /// <summary>Saves checked discovery, retaining credentials only for the same server instance.</summary>
    public async Task<(ServerContext Context, bool Added)> SaveDiscoveredServerAsync(ConnectionLink link,
        ServerInfoResponse info, string? displayName = null, bool preserveListedAddress = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(info);
        if (info.InstanceId == Guid.Empty) throw new AppApiException(AppApiError.InvalidResponse);
        var address = ServerContext.NormalizeAddress(link.ServerAddress);
        info = await VerifyServerAsync(address, cancellationToken, info, firstUse: true).ConfigureAwait(false);
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            var existing = FindProfile(contexts, info.InstanceId, address);
            var listed = contexts.FirstOrDefault(item => item.ServerAddress == address && !item.Hidden);
            // A moved server keeps its previous address until the new login succeeds.
            if (existing is not null && existing.ServerAddress != address)
                return (CreateListedContext(existing), true);
            // Even a known profile must authenticate before displacing another instance at this address.
            if (existing is not null && (!preserveListedAddress || existing.Hidden) &&
                (listed is null || listed.InstanceId == info.InstanceId))
            {
                var serverName = info.SetupRequired && string.IsNullOrWhiteSpace(info.Name)
                    ? existing.ServerName ?? address.Host
                    : info.Name;
                var changed = existing.Hidden ||
                              existing.SetupRequired != info.SetupRequired || existing.ServerName != serverName ||
                              contexts.Count(item =>
                                  ReplacesStoredServer(item, info.InstanceId, address)) > 1;
                existing = existing with
                {
                    ServerAddress = address,
                    ServerName = serverName,
                    ServerIdentityKey = info.IdentityKey,
                    SetupRequired = info.SetupRequired,
                    Hidden = false,
                    AutoConnect = existing is { Hidden: false, AutoConnect: true },
                    Session = existing.Hidden ? null : existing.Session,
                    PendingConnectionLinkCode = existing.Hidden ? link.ReferenceCode : existing.PendingConnectionLinkCode
                };
                if (changed) await SaveServerAsync(contexts, existing, cancellationToken).ConfigureAwait(false);
                if (!_runtimeContexts.TryGetValue(new ServerContextKey(info.InstanceId, address), out var runtime))
                    return (CreateListedContext(existing), changed);

                runtime.SetServerName(serverName);
                runtime.SetSetupRequired(info.SetupRequired);
                return (runtime, changed);
            }

            // Adding to the visible list can preserve an existing route, including when an alias reaches the same instance.
            if (!preserveListedAddress || existing is not { Hidden: false })
                existing = listed;
            if (existing is not null) return (CreateListedContext(existing), false);

            var context = new ServerContext(address, info.InstanceId,
                string.IsNullOrWhiteSpace(displayName) ? link.DisplayName ?? "Гость" : displayName.Trim(), null,
                state: info.PasswordRequired ? ServerContextState.PasswordRequired : ServerContextState.Disconnected,
                autoConnect: false, serverName: info.Name, pendingConnectionLinkCode: link.ReferenceCode,
                setupRequired: info.SetupRequired, serverIdentityKey: info.IdentityKey);
            // A failed first login may have pinned this instance at a different address without creating a profile.
            await SaveServerAsync(contexts, context.ToStored(), cancellationToken,
                ServerTrustPin.Create(address, info.InstanceId, info.IdentityKey)).ConfigureAwait(false);
            return (context, true);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    internal async Task<bool> IsCurrentVisibleContextAsync(ServerContext context,
        CancellationToken cancellationToken = default)
    {
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            return contexts.Any(item => item.InstanceId == context.InstanceId &&
                                        item.ServerAddress == context.ServerAddress && item.UserId == context.UserId &&
                                        item.ProfileSecret == context.ProfileSecret && !item.Hidden);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    internal async Task SaveCompletedServerSetupAsync(ServerContext context, string serverName,
        CancellationToken cancellationToken)
    {
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            context.SetServerName(serverName);
            context.SetSetupRequired(false);
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            var stored = contexts.SingleOrDefault(item => !item.Hidden && item.InstanceId == context.InstanceId &&
                                                          item.ServerAddress == context.ServerAddress);
            if (stored is null || (!stored.SetupRequired && stored.ServerName == serverName)) return;
            await SaveServerAsync(contexts, stored with { SetupRequired = false, ServerName = serverName },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private async Task<HardwareFingerprintDto?> ReadHardwareFingerprintAsync(CancellationToken cancellationToken)
    {
        if (hardwareFingerprintProvider is null) return null;
        try
        {
            var fingerprint = await hardwareFingerprintProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var contract = fingerprint.ToContract();
            if (contract.Platform == HardwarePlatform.Unknown || contract.Components.Count == 0)
                return null;
            contract.Validate();
            return contract;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Hardware collection is optional and must never prevent a normal connection.
            return null;
        }
    }

    public Task<ServerContext> ConnectAsync(ConnectionLink link, string? serverPassword, string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        return ConnectAsync(link, serverPassword, displayName, null, cancellationToken);
    }

    /// <summary>Connects with discovery already verified for the current link activation.</summary>
    public Task<ServerContext> ConnectAsync(ConnectionLink link, string? serverPassword, string? displayName,
        ServerInfoResponse? verifiedInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        return ConnectWithFenceAsync(link, serverPassword, displayName, verifiedInfo,
            CaptureConnectionFence(link.ServerAddress), cancellationToken);
    }

    /// <summary>Snapshots a transport generation before waiting for any connection/activation gate.</summary>
    public ServerRouteFence? CaptureConnectionFence(Uri address) =>
        appApi is IServerTrustTransitionReceiver && ClientApplicationAddressPolicy.IsValidHttpOrigin(address)
            ? ServerHttpTransport.CaptureConnectionFence(address) : null;

    public static void RequireConnectionFence(ServerRouteFence? fence)
    {
        if (fence is not null) ServerHttpTransport.RequireConnectionFence(fence);
    }

    internal Task<ServerContext> ConnectWithFenceAsync(ConnectionLink link, string? serverPassword, string? displayName,
        ServerInfoResponse? verifiedInfo, ServerRouteFence? connectionFence, CancellationToken cancellationToken)
    {
        ClientOperationalDiagnostics.SetLastServerOrigin(link.ServerAddress);
        return AtAddressAsync(link.ServerAddress,
            () => ConnectCoreAsync(link, serverPassword, displayName, verifiedInfo, cancellationToken,
                connectionFence: connectionFence), cancellationToken);
    }

    /// <summary>Reconnects an imported profile only after discovery confirms its saved server and user identities.</summary>
    public Task<ServerContext> ConnectExistingProfileAsync(StoredServerContext profile, string? serverPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.InstanceId == Guid.Empty || profile.UserId == Guid.Empty ||
            string.IsNullOrWhiteSpace(profile.ProfileSecret))
            throw new InvalidDataException("The saved profile identity is incomplete.");
        var address = ServerContext.NormalizeAddress(profile.ServerAddress);
        ClientOperationalDiagnostics.SetLastServerOrigin(address);
        return AtAddressAsync(address, () => ConnectExistingProfileCoreAsync(profile, serverPassword,
            cancellationToken), cancellationToken);
    }

    private async Task<ServerContext> ConnectExistingProfileCoreAsync(StoredServerContext profile,
        string? serverPassword, CancellationToken cancellationToken)
    {
        var address = ServerContext.NormalizeAddress(profile.ServerAddress);
        var info = await VerifyServerAsync(address, cancellationToken, expectedInstance: profile.InstanceId)
            .ConfigureAwait(false);
        return await ConnectCoreAsync(new ConnectionLink(address, null), serverPassword, profile.DisplayName,
            info, cancellationToken, profile).ConfigureAwait(false);
    }

    private async Task<ServerContext> ConnectCoreAsync(ConnectionLink link, string? serverPassword, string? displayName,
        ServerInfoResponse? verifiedInfo, CancellationToken cancellationToken, StoredServerContext? expectedProfile = null,
        ServerRouteFence? connectionFence = null)
    {
        var address = ServerContext.NormalizeAddress(link.ServerAddress);
        if (connectionFence is not null && connectionFence.Origin != address)
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
        RequireConnectionFence(connectionFence);
        if (!ConnectionLinkParser.IsValidReference(link.ReferenceCode))
            throw new InvalidDataException("Invalid connection link code.");
        long revision;
        List<StoredServerContext> original;
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            revision = _addressGates.ReadRevision(address);
            original = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _storeGate.Release();
        }

        var info = await VerifyServerAsync(address, cancellationToken, verifiedInfo, expectedProfile?.InstanceId,
            firstUse: expectedProfile is null, expectedContext: expectedProfile).ConfigureAwait(false);
        RequireConnectionFence(connectionFence);
        var existing = FindProfile(original, info.InstanceId, address);
        if (expectedProfile is not null &&
            (existing is null || existing.UserId != expectedProfile.UserId || existing.ProfileSecret != expectedProfile.ProfileSecret ||
             existing.DeviceId != expectedProfile.DeviceId || existing.DeviceSecret != expectedProfile.DeviceSecret ||
             existing.ProfileIdentityKey != expectedProfile.ProfileIdentityKey))
            throw new AppApiException(AppApiError.RequestFailed, "ProfileIdentityMismatch");
        if (info.PasswordRequired && string.IsNullOrWhiteSpace(serverPassword))
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.ServerPasswordRequired);
        var deviceId = existing?.DeviceId is { } savedDevice && savedDevice != Guid.Empty
            ? savedDevice : Guid.NewGuid();
        var deviceSecret = existing?.DeviceSecret;
        if (string.IsNullOrWhiteSpace(deviceSecret))
            deviceSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var profileIdentityKey = existing?.ProfileIdentityKey;
        if (string.IsNullOrWhiteSpace(profileIdentityKey))
        {
            using var identity = System.Security.Cryptography.ECDsa.Create(
                System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            profileIdentityKey = Convert.ToBase64String(identity.ExportPkcs8PrivateKey());
        }
        var request = new ConnectRequest(Guid.NewGuid(),
            string.IsNullOrWhiteSpace(displayName)
                ? link.DisplayName ?? existing?.DisplayName ?? "Гость"
                : displayName.Trim(),
            serverPassword, existing?.ProfileSecret,
            await ReadHardwareFingerprintAsync(cancellationToken).ConfigureAwait(false))
        {
            InstanceId = info.InstanceId,
            ConnectionLinkCode = link.ReferenceCode,
            SelectedPresence = string.IsNullOrWhiteSpace(existing?.ProfileSecret) ? PresenceProvider?.Invoke() : null,
            ClientVersion = ClientBuild.InformationalVersion,
            DeviceId = deviceId,
            DeviceSecret = deviceSecret,
            ProfileIdentityPublicKey = ExportIdentityPublicKey(profileIdentityKey),
            DeviceName = Environment.MachineName
        };
        var pin = ServerTrustPin.Create(address, info.InstanceId, info.IdentityKey);
        using var attempt = (appApi as IServerTrustReceiver)?.BeginAttempt(pin.Address, pin.InstanceId, pin.IdentityKey);
        var login = attempt?.App ?? appApi;
        RequireConnectionFence(connectionFence);
        var response = await login.ConnectAsync(address, request, cancellationToken).ConfigureAwait(false);
        try
        {
            if (expectedProfile is not null && response.UserId != expectedProfile.UserId)
                throw new AppApiException(AppApiError.RequestFailed, "ProfileIdentityMismatch");
            if (response.DeviceId != deviceId)
                throw new AppApiException(AppApiError.InvalidResponse);
            var serverName = info.SetupRequired && string.IsNullOrWhiteSpace(info.Name)
                ? existing?.ServerName
                : info.Name;
            var context = new ServerContext(address, info.InstanceId, response.DisplayName,
                response.ProfileSecret ?? existing?.ProfileSecret,
                response.Session, ServerContextState.Connected, response.UserId, true, serverName,
                setupRequired: response.SetupRequired,
                deviceId: response.DeviceId,
                deviceSecret: deviceSecret, profileIdentityKey: profileIdentityKey, serverIdentityKey: info.IdentityKey,
                firstConnectionLinkCode: string.IsNullOrWhiteSpace(existing?.ProfileSecret)
                    ? link.ReferenceCode : existing.FirstConnectionLinkCode)
            {
                IsFirstConnection = existing is null ||
                                    (existing.UserId == Guid.Empty && existing.Session is null &&
                                     string.IsNullOrWhiteSpace(existing.ProfileSecret))
            };
            context.ObserveRelease(info);
            await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                EnsureRevision(address, revision);
                if (FindProfile(contexts, info.InstanceId, address) != existing) throw Superseded();
                await SaveServerAsync(contexts, context.ToStored(), cancellationToken, pin).ConfigureAwait(false);
                TrackRuntimeContext(context);
                return context;
            }
            finally
            {
                _storeGate.Release();
            }
        }
        catch
        {
            await AbandonConnectionAsync(login, address, info.InstanceId, info.IdentityKey, response,
                string.IsNullOrWhiteSpace(existing?.ProfileSecret)).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task AbandonConnectionAsync(IAppApi login, Uri address, Guid instanceId, string? identityKey,
        ConnectResponse response,
        bool deleteNewProfile)
    {
        // Cleanup must outlive the cancelled request, but an unavailable server must not block the UI indefinitely.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (deleteNewProfile && response.ProfileSecret is { Length: > 0 } secret)
                await login.DeleteProfileAsync(address, new DeleteProfileRequest(Guid.NewGuid(), instanceId, secret),
                        cleanup.Token)
                    .ConfigureAwait(false);
            else
                await login.LogoutAsync(address,
                    ServerHttpTransport.BindSessionToken(address, instanceId, identityKey, response.Session.SessionToken),
                    cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordRemoteCleanupFailure(exception, "AbandonConnection", instanceId, cleanup.IsCancellationRequested);
        }
    }

    private static string BindStoredSessionToken(StoredServerContext stored, string rawToken) =>
        ServerHttpTransport.BindSessionToken(stored.ServerAddress, stored.InstanceId, stored.ServerIdentityKey, rawToken);

    private static void RecordRemoteCleanupFailure(Exception exception, string operation, Guid? instanceId = null,
        bool cleanupDeadline = false)
    {
        var deadlineExceeded = exception is AppApiException { Code: AppApiError.Timeout } ||
                               (cleanupDeadline && exception is OperationCanceledException);
        ClientFailureDiagnostics.Record(exception, $"Connection.{operation}",
            instanceId: instanceId, stage: deadlineExceeded ? "CleanupDeadline" : "RemoteCleanup",
            failureCode: deadlineExceeded ? "CleanupDeadlineExceeded" : "RemoteCleanupFailed");
    }

    /// <summary>Gets the saved session key for a news request after verifying the server instance.</summary>
    internal Task<string> GetNewsAccessTokenAsync(ServerContext context, CancellationToken cancellationToken) =>
        AtAddressAsync(context.ServerAddress, async () =>
        {
            var revision = _addressGates.ReadRevision(context.ServerAddress);
            await VerifyServerAsync(context.ServerAddress, cancellationToken,
                expectedInstance: context.InstanceId).ConfigureAwait(false);

            var stored = (await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault(item =>
                item.InstanceId == context.InstanceId && item.ServerAddress == context.ServerAddress);
            EnsureRevision(context.ServerAddress, revision);
            if (stored is not { AutoConnect: true, Hidden: false, Session: { } credential } ||
                stored.UserId != context.UserId)
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionRevoked);
            return BindStoredSessionToken(stored, ReadSavedSession(stored, credential).SessionToken);
        }, cancellationToken);

    /// <summary>Retries a previously saved session after a transport failure.</summary>
    public Task<ConnectionRestoreResult> RecoverAsync(ServerContext context,
        CancellationToken cancellationToken = default) =>
        AtAddressAsync(context.ServerAddress, async () =>
        {
            var source = (await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false)).Single(item =>
                item.InstanceId == context.InstanceId && item.ServerAddress == context.ServerAddress);
            return await RestoreContextAsync(source, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    internal Task<bool> RejectSessionAsync(ServerContext context, string reason, CancellationToken cancellationToken) =>
        AtAddressAsync(context.ServerAddress, async () =>
        {
            var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
            if (!_runtimeContexts.TryGetValue(key, out var active) || !ReferenceEquals(active, context)) return false;
            await RetireRejectedSessionAsync(context.ToStored(), context,
                _addressGates.ReadRevision(context.ServerAddress),
                reason).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>Restores saved user sessions independently, preserving healthy contexts when one fails.</summary>
    public Task<IReadOnlyList<ConnectionRestoreResult>> RestoreAsync(CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(null, cancellationToken);
    }

    /// <summary>Loads every saved context while allowing the caller to choose which ones may connect during startup.</summary>
    public Task<IReadOnlyList<ConnectionRestoreResult>> RestoreAsync(Func<ConnectionRestoreResult, Task> onRestored,
        Func<StoredServerContext, bool> autoConnect, CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(onRestored, cancellationToken, autoConnect);
    }

    internal Task<IReadOnlyList<ConnectionRestoreResult>> RestoreSavedAsync(
        Func<IReadOnlyList<ConnectionRestoreResult>, bool, Task> onSaved,
        Func<ConnectionRestoreResult, Task> onRestored,
        Func<StoredServerContext, bool> autoConnect, CancellationToken cancellationToken)
    {
        return RestoreCoreAsync(onRestored, cancellationToken, autoConnect, onSaved);
    }

    private async Task<IReadOnlyList<ConnectionRestoreResult>> RestoreCoreAsync(
        Func<ConnectionRestoreResult, Task>? onRestored,
        CancellationToken cancellationToken, Func<StoredServerContext, bool>? autoConnect = null,
        Func<IReadOnlyList<ConnectionRestoreResult>, bool, Task>? onSaved = null)
    {
        await RestoreTrustAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
        if (onSaved is not null)
            await onSaved((ConnectionRestoreResult[])
                [
                    .. snapshot.Where(stored => !stored.Hidden)
                        .Select(stored => DisconnectedResult(stored, false))
                ],
                false).ConfigureAwait(false);
        var (storedContexts, verified) = await ReconcileSavedServersAsync(cancellationToken, snapshot)
            .ConfigureAwait(false);
        if (onSaved is not null)
            await onSaved((ConnectionRestoreResult[])
                [
                    .. storedContexts.Where(stored => !stored.Hidden).Select(stored => DisconnectedResult(stored,
                        verified.Contains(new ServerContextKey(stored.InstanceId, stored.ServerAddress))))
                ], true)
                .ConfigureAwait(false);
        storedContexts = [.. storedContexts.Where(stored => !stored.Hidden)];
        if (autoConnect is not null)
            storedContexts =
            [
                .. storedContexts.Select(stored => stored with
                {
                    AutoConnect = stored.AutoConnect && autoConnect(stored)
                })
            ];
        if (storedContexts.Count == 0) return [];

        using var concurrency = new SemaphoreSlim(Math.Min(RestoreMaximumConcurrency, storedContexts.Count));
        var results = new ConnectionRestoreResult[storedContexts.Count];
        var tasks = storedContexts.Select((stored, index) => RestoreOneAsync(stored, index, results, concurrency,
            onRestored, verified.Contains(new ServerContextKey(stored.InstanceId, stored.ServerAddress)),
            cancellationToken));
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    private static ConnectionRestoreResult DisconnectedResult(StoredServerContext stored, bool identityVerified)
    {
        var context = ServerContext.FromStored(stored with { AutoConnect = false });
        return new ConnectionRestoreResult(stored, context) { IdentityVerified = identityVerified };
    }

    public async Task LogoutAsync(ServerContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = context.ToStored().Session is { } session ? context.BindSessionToken(session.SessionToken) : null;
        await ClearLocalSessionAsync(context, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(accessToken))
            await LogoutVerifiedSessionAsync(context.ServerAddress, context.InstanceId, accessToken, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>Ends every persisted user session independently before an explicit application exit.</summary>
    public async Task LogoutAllAsync(CancellationToken cancellationToken = default)
    {
        var storedContexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
        if (storedContexts.Count == 0) return;

        using var concurrency = new SemaphoreSlim(Math.Min(RestoreMaximumConcurrency, storedContexts.Count));
        var tasks = storedContexts.Select(stored => LogoutStoredAsync(stored, concurrency));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>Disconnects a context locally even when its server is unavailable.</summary>
    public async Task DisconnectAsync(ServerContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = context.ToStored().Session is { } session ? context.BindSessionToken(session.SessionToken) : null;
        await ClearLocalSessionAsync(context, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(accessToken))
                await LogoutVerifiedSessionAsync(context.ServerAddress, context.InstanceId, accessToken,
                        cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            RecordRemoteCleanupFailure(exception, "Disconnect", context.InstanceId);
        }
    }

    /// <summary>Hides a server locally while preserving the profile credential for a later link activation.</summary>
    public async Task HideAsync(ServerContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
        var sessionsToLogout = new HashSet<string>(StringComparer.Ordinal);
        if (context.SessionToken is { Length: > 0 } accessToken)
            sessionsToLogout.Add(accessToken);
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            var index = contexts.FindIndex(item => item.InstanceId == key.InstanceId &&
                                                   item.ServerAddress == key.ServerAddress);
            if (index >= 0)
            {
                if (contexts[index].Session?.SessionToken is { Length: > 0 } savedToken)
                    sessionsToLogout.Add(BindStoredSessionToken(contexts[index], savedToken));
                contexts[index] = contexts[index].AsHidden();
                await credentialStore.SaveAsync(contexts, cancellationToken).ConfigureAwait(false);
            }

            if (_runtimeContexts.TryGetValue(key, out var runtime) &&
                runtime.SessionToken is { Length: > 0 } runtimeToken)
                sessionsToLogout.Add(runtimeToken);

            AdvanceRevision(key.ServerAddress);
            if (runtime is not null && !ReferenceEquals(runtime, context))
            {
                runtime.SetHidden(true);
                runtime.Disconnect();
                runtime.SetAutoConnect(false);
                ForgetRuntimeContext(runtime);
            }

            context.SetHidden(true);
            context.Disconnect();
            context.SetAutoConnect(false);
            ForgetRuntimeContext(context);

            // Register before releasing the store gate. Hiding stays local and remote
            // cleanup may finish after the context has disappeared from the shell.
            foreach (var token in sessionsToLogout)
            {
                var logout = Task.Run(() => LogoutHiddenSessionAsync(key.ServerAddress, key.InstanceId, token),
                    CancellationToken.None);
                _pendingHiddenLogouts = _pendingHiddenLogouts.IsCompleted
                    ? logout
                    : Task.WhenAll(_pendingHiddenLogouts, logout);
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    internal async Task WaitForPendingLogoutsAsync()
    {
        // A concurrent hide may still be committing its local write. Take the
        // snapshot behind that write and release the gate before waiting on I/O.
        Task pending;
        await _storeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            pending = _pendingHiddenLogouts;
        }
        finally
        {
            _storeGate.Release();
        }

        await pending.ConfigureAwait(false);
    }

    private async Task LogoutHiddenSessionAsync(Uri address, Guid instanceId, string accessToken)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await LogoutVerifiedSessionAsync(address, instanceId, accessToken, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordRemoteCleanupFailure(exception, "HideServer", instanceId, cleanup.IsCancellationRequested);
        }
    }

    private async Task LogoutVerifiedSessionAsync(Uri address, Guid instanceId, string sessionToken,
        CancellationToken cancellationToken)
    {
        await VerifyServerAsync(address, cancellationToken, expectedInstance: instanceId).ConfigureAwait(false);
        await appApi.LogoutAsync(address, sessionToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a profile remotely before removing its local credentials.</summary>
    public async Task DeleteProfileAsync(ServerContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var address = context.ServerAddress;
        var instanceId = context.InstanceId;
        var userId = context.UserId;
        var secret = context.ProfileSecret;
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("This server context has no profile credential to delete.");

        await VerifyServerAsync(address, cancellationToken, expectedInstance: instanceId).ConfigureAwait(false);
        await appApi.DeleteProfileAsync(address, new DeleteProfileRequest(Guid.NewGuid(), instanceId, secret),
            cancellationToken).ConfigureAwait(false);
        // The server has confirmed deletion. Complete the matching local cleanup even if the caller is shutting down.
        await RemoveLocalAsync(context, userId, secret, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ClearLocalSessionAsync(ServerContext context, CancellationToken cancellationToken)
    {
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_runtimeContexts.TryGetValue(new ServerContextKey(context.InstanceId, context.ServerAddress),
                    out var current) &&
                !ReferenceEquals(context, current))
                throw Superseded();
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            var index = contexts.FindIndex(item =>
                item.InstanceId == context.InstanceId && item.ServerAddress == context.ServerAddress);
            if (index >= 0)
            {
                contexts[index] = contexts[index] with { Session = null, AutoConnect = false };
                await credentialStore.SaveAsync(contexts, cancellationToken).ConfigureAwait(false);
            }

            AdvanceRevision(context.ServerAddress);
            context.Disconnect();
            context.SetAutoConnect(false);
            ForgetRuntimeContext(context);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private async Task RemoveLocalAsync(ServerContext context, Guid expectedUserId, string expectedSecret,
        CancellationToken cancellationToken)
    {
        await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
            var removed = contexts.Where(item => item.InstanceId == context.InstanceId &&
                                                 item.UserId == expectedUserId && item.ProfileSecret == expectedSecret)
                .ToArray();
            if (removed.Length > 0)
            {
                contexts.RemoveAll(item => item.InstanceId == context.InstanceId &&
                                           item.UserId == expectedUserId && item.ProfileSecret == expectedSecret);
                await credentialStore.SaveAsync(contexts, cancellationToken).ConfigureAwait(false);
            }

            foreach (var address in removed.Select(item => item.ServerAddress)
                         .Append(context.ServerAddress).Distinct())
                AdvanceRevision(address);
            foreach (var pair in _runtimeContexts.Where(pair => pair.Key.InstanceId == context.InstanceId &&
                                                                pair.Value.UserId == expectedUserId &&
                                                                pair.Value.ProfileSecret == expectedSecret).ToArray())
            {
                pair.Value.Disconnect();
                pair.Value.SetAutoConnect(false);
                ForgetRuntimeContext(pair.Value);
                AdvanceRevision(pair.Key.ServerAddress);
            }

            ForgetRuntimeContext(context);
            context.Disconnect();
            context.SetAutoConnect(false);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private async Task<List<StoredServerContext>> LoadNormalizedAsync(CancellationToken cancellationToken)
    {
        return
        [
            .. (await credentialStore.LoadAsync(cancellationToken).ConfigureAwait(false)).Select(item => item with
            {
                ServerAddress = ServerContext.NormalizeAddress(item.ServerAddress)
            })
        ];
    }

    /// <summary>Matches a saved server slot by its address or a verified instance identity.</summary>
    internal static bool MatchesServer(Guid instanceId, Uri address, Guid otherInstanceId, Uri otherAddress)
    {
        return instanceId == otherInstanceId || address == otherAddress;
    }

    internal bool IsSuperseded(ServerContext context)
    {
        return _runtimeContexts.Any(pair =>
            MatchesServer(pair.Key.InstanceId, pair.Key.ServerAddress, context.InstanceId, context.ServerAddress) &&
            !ReferenceEquals(pair.Value, context));
    }

    private static StoredServerContext? FindProfile(IEnumerable<StoredServerContext> contexts, Guid instanceId,
        Uri address)
    {
        return contexts.Where(item => item.InstanceId == instanceId)
            .OrderByDescending(item => item.ServerAddress == address)
            .ThenByDescending(item => !string.IsNullOrWhiteSpace(item.ProfileSecret))
            .ThenByDescending(item => item.Session?.ExpiresAt)
            .FirstOrDefault();
    }

    private static ServerContext CreateListedContext(StoredServerContext stored) =>
        ServerContext.FromStored(stored, ServerContextState.New);

    private static bool ReplacesStoredServer(StoredServerContext existing, Guid instanceId, Uri address) =>
        existing.InstanceId == instanceId || (existing.ServerAddress == address && !existing.Hidden);

    // Called under _storeGate only after discovery has verified the replacement identity.
    private async Task SaveServerAsync(List<StoredServerContext> contexts, StoredServerContext replacement,
        CancellationToken cancellationToken, ServerTrustPin? verifiedPin = null)
    {
        var matches = contexts.Where(ReplacedBy).ToArray();
        var index = contexts.FindIndex(ReplacedBy);
        contexts.RemoveAll(ReplacedBy);
        contexts.Insert(index < 0 ? contexts.Count : index, replacement);
        // A shared address has one visible entry, but each instance owns its profile credential.
        contexts.AddRange(matches
            .Where(item => item.InstanceId != replacement.InstanceId && !string.IsNullOrWhiteSpace(item.ProfileSecret))
            .Select(item => item.AsHidden()));
        if (verifiedPin is null)
            await credentialStore.SaveAsync(contexts, cancellationToken).ConfigureAwait(false);
        else
        {
            await credentialStore.SaveVerifiedAsync(contexts, [verifiedPin], cancellationToken).ConfigureAwait(false);
            RegisterKnownServers([verifiedPin]);
        }

        foreach (var address in matches.Select(item => item.ServerAddress).Append(replacement.ServerAddress).Distinct())
            AdvanceRevision(address);
        foreach (var pair in _runtimeContexts.ToArray())
        {
            if (!MatchesServer(pair.Key.InstanceId, pair.Key.ServerAddress, replacement.InstanceId,
                    replacement.ServerAddress) ||
                pair.Key == new ServerContextKey(replacement.InstanceId, replacement.ServerAddress)) continue;
            pair.Value.Disconnect();
            pair.Value.SetAutoConnect(false);
            ForgetRuntimeContext(pair.Value);
        }

        return;

        bool ReplacedBy(StoredServerContext item) =>
            ReplacesStoredServer(item, replacement.InstanceId, replacement.ServerAddress);
    }

    private async Task<(List<StoredServerContext> Contexts, HashSet<ServerContextKey> Verified)>
        ReconcileSavedServersAsync(CancellationToken cancellationToken,
            List<StoredServerContext>? initialSnapshot = null)
    {
        var snapshot = initialSnapshot ?? await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
        HashSet<ServerContextKey> verified = [];
        var duplicates = snapshot.Where(item => !item.Hidden).GroupBy(item => item.ServerAddress)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key).ToArray();
        foreach (var address in duplicates)
            await AtAddressAsync(address, async () =>
            {
                var revision = _addressGates.ReadRevision(address);
                ServerInfoResponse info;
                try
                {
                    info = await VerifyServerAsync(address, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return false;
                } // Offline entries remain intact until their identity can be verified.

                await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_addressGates.ReadRevision(address) != revision) return false;
                    var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
                    var matching = FindProfile(contexts.Where(item => !item.Hidden && item.ServerAddress == address),
                        info.InstanceId, address);
                    if (matching is null) return false;
                    await SaveServerAsync(contexts, matching with
                    {
                        ServerName = info.Name,
                        SetupRequired = info.SetupRequired
                    }, cancellationToken)
                        .ConfigureAwait(false);
                    verified.Add(new ServerContextKey(info.InstanceId, address));
                    return true;
                }
                finally
                {
                    _storeGate.Release();
                }
            }, cancellationToken).ConfigureAwait(false);

        return (await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false), verified);
    }

    private async Task RestoreOneAsync(StoredServerContext stored, int index,
        ConnectionRestoreResult[] results, SemaphoreSlim concurrency, Func<ConnectionRestoreResult, Task>? onRestored,
        bool identityVerified, CancellationToken cancellationToken)
    {
        await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                results[index] = await AtAddressAsync(stored.ServerAddress,
                        () => RestoreContextAsync(stored, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                results[index] = DisconnectedResult(stored, identityVerified);
                return;
            }

            results[index] = results[index] with
            {
                IdentityVerified = results[index].IdentityVerified || identityVerified
            };
        }
        finally
        {
            concurrency.Release();
        }

        if (onRestored is not null) await onRestored(results[index]).ConfigureAwait(false);
    }

    private async Task<ConnectionRestoreResult> RestoreContextAsync(StoredServerContext stored,
        CancellationToken cancellationToken)
    {
        var revision = _addressGates.ReadRevision(stored.ServerAddress);
        var context = ServerContext.FromStored(stored);
        if (!stored.AutoConnect || stored.Hidden)
            return new ConnectionRestoreResult(stored, context);

        try
        {
            var info = await VerifyServerAsync(stored.ServerAddress, cancellationToken,
                expectedInstance: stored.InstanceId, expectedContext: stored).ConfigureAwait(false);
            context.ObserveRelease(info);
            context.SetSetupRequired(info.SetupRequired);
            if (!info.SetupRequired && !string.IsNullOrWhiteSpace(info.Name)) context.SetServerName(info.Name);
            if (stored.Session is null && stored.AutoConnect)
            {
                var connected = await ConnectCoreAsync(new ConnectionLink(stored.ServerAddress, null), null,
                    stored.DisplayName, info, cancellationToken, stored).ConfigureAwait(false);
                return new ConnectionRestoreResult(connected.ToStored(), connected) { IdentityVerified = true };
            }
            if (string.IsNullOrWhiteSpace(stored.Session?.SessionToken) && info.PasswordRequired)
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.ServerPasswordRequired);

            var session = ReadSavedSession(stored, stored.Session);
            EnsureRevision(stored.ServerAddress, revision);
            await appApi.SendPresenceHeartbeatAsync(stored.ServerAddress, BindStoredSessionToken(stored, session.SessionToken),
                new PresenceHeartbeatRequest(Guid.NewGuid(), IsActive: false), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureRevision(stored.ServerAddress, revision);
                var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
                var current = contexts.SingleOrDefault(item =>
                    item.InstanceId == stored.InstanceId && item.ServerAddress == stored.ServerAddress);
                if (current != stored) throw Superseded();
                var serverName = info.SetupRequired && string.IsNullOrWhiteSpace(info.Name)
                    ? current.ServerName
                    : info.Name;
                if (current.SetupRequired != info.SetupRequired || current.ServerName != serverName)
                {
                    var refreshed = current with { SetupRequired = info.SetupRequired, ServerName = serverName };
                    await SaveServerAsync(contexts, refreshed, cancellationToken).ConfigureAwait(false);
                    stored = refreshed;
                }

                context.AcceptSession(session);
                TrackRuntimeContext(context);
            }
            finally
            {
                _storeGate.Release();
            }

            return new ConnectionRestoreResult(stored, context) { IdentityVerified = true };
        }
        catch (AppApiException exception)
        {
            if (RequiresExplicitSignIn(exception.ServerCode))
                await RetireRejectedSessionAsync(stored, context, revision, exception.ServerCode!)
                    .ConfigureAwait(false);
            else
                context.FailConnection();
            return new ConnectionRestoreResult(stored, context, exception.Code, exception.ServerCode);
        }
    }

    private SessionTokenResponse ReadSavedSession(StoredServerContext stored, StoredSessionCredential? credential)
    {
        if (credential is null || string.IsNullOrWhiteSpace(credential.SessionToken) ||
            ServerHttpTransport.IsLocalSessionCapability(credential.SessionToken) ||
            credential.SessionId == Guid.Empty || credential.UserId == Guid.Empty ||
            credential.UserId != stored.UserId ||
            credential.PasswordVersion < 1 || credential.ExpiresAt == default ||
            (appApi as IServerClock)?.GetServerUtcNow(stored.ServerAddress) is { } now && credential.ExpiresAt <= now)
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionExpired);
        return new SessionTokenResponse(credential.SessionToken, credential.ExpiresAt, credential.PasswordVersion,
            credential.UserId, credential.SessionId);
    }

    private async Task RetireRejectedSessionAsync(StoredServerContext source, ServerContext context, long revision,
        string reason)
    {
        await _storeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_addressGates.ReadRevision(source.ServerAddress) != revision) return;

            context.Disconnect();
            context.SetAutoConnect(false);
            context.FailConnection(reason == ApiErrorCodes.ServerPasswordRequired);
            ForgetRuntimeContext(context);
            var contexts = await LoadNormalizedAsync(CancellationToken.None).ConfigureAwait(false);
            var index = contexts.FindIndex(item => item.InstanceId == source.InstanceId &&
                                                   item.ServerAddress == source.ServerAddress &&
                                                   item.UserId == source.UserId &&
                                                   item.Session == source.Session);
            if (index < 0) return;

            AdvanceRevision(source.ServerAddress);
            contexts[index] = contexts[index] with { Session = null, AutoConnect = false };
            await credentialStore.SaveAsync(contexts, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not persist the end of a rejected server session.");
        }
        finally
        {
            _storeGate.Release();
        }
    }

    public static bool RequiresExplicitSignIn(string? serverCode) =>
        serverCode is ApiErrorCodes.SessionExpired or ApiErrorCodes.SessionRevoked or ApiErrorCodes.Kicked
            or ApiErrorCodes.Banned or ApiErrorCodes.ServerPasswordRequired or "InvalidInstance";

    private static string ExportIdentityPublicKey(string privateKey)
    {
        using var identity = System.Security.Cryptography.ECDsa.Create();
        identity.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        return Convert.ToBase64String(identity.ExportSubjectPublicKeyInfo());
    }

    private async Task LogoutStoredAsync(StoredServerContext stored, SemaphoreSlim concurrency)
    {
        await concurrency.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _runtimeContexts.TryGetValue(new ServerContextKey(stored.InstanceId, stored.ServerAddress),
                out var runtime);
            if (stored.Session?.SessionToken is { Length: > 0 } token)
                await LogoutHiddenSessionAsync(stored.ServerAddress, stored.InstanceId, BindStoredSessionToken(stored, token))
                    .ConfigureAwait(false);

            await _storeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var contexts = await LoadNormalizedAsync(CancellationToken.None).ConfigureAwait(false);
                var index = contexts.FindIndex(item => item.InstanceId == stored.InstanceId &&
                                                       ServerContext.NormalizeAddress(item.ServerAddress) ==
                                                       ServerContext.NormalizeAddress(stored.ServerAddress));
                if (index < 0) return;

                var current = contexts[index];
                if (current.Session != stored.Session) return;

                contexts[index] = current with { Session = null, AutoConnect = false };
                await credentialStore.SaveAsync(contexts, CancellationToken.None).ConfigureAwait(false);
                AdvanceRevision(stored.ServerAddress);
                if (runtime is not null)
                {
                    runtime.Disconnect();
                    runtime.SetAutoConnect(false);
                    ForgetRuntimeContext(runtime);
                }
            }
            finally
            {
                _storeGate.Release();
            }
        }
        finally
        {
            concurrency.Release();
        }
    }

    private void TrackRuntimeContext(ServerContext context)
    {
        _runtimeContexts[new ServerContextKey(context.InstanceId, context.ServerAddress)] = context;
    }

    private void ForgetRuntimeContext(ServerContext context)
    {
        _runtimeContexts.TryRemove(new KeyValuePair<ServerContextKey, ServerContext>(
            new ServerContextKey(context.InstanceId, context.ServerAddress), context));
    }

    private async Task<T> AtAddressAsync<T>(Uri address, Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        using var lease = await _addressGates.EnterAsync(ServerContext.NormalizeAddress(address), cancellationToken)
            .ConfigureAwait(false);
        return await operation().ConfigureAwait(false);
    }

    private void AdvanceRevision(Uri address)
    {
        var normalized = ServerContext.NormalizeAddress(address);
        _addressGates.AdvanceRevision(normalized);
    }

    private void EnsureRevision(Uri address, long revision)
    {
        if (_addressGates.ReadRevision(address) != revision) throw Superseded();
    }

    private static OperationCanceledException Superseded()
    {
        return new OperationCanceledException("The server operation was superseded.");
    }
}
