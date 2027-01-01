using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

public sealed partial class ConnectionCoordinator
{
    /// <summary>Loads existing bindings for credential-free previews, including servers without an active session.</summary>
    public Task RestoreTrustAsync(CancellationToken cancellationToken = default) =>
        appApi is IServerTrustReceiver ? ReadKnownServersAsync(cancellationToken) : Task.CompletedTask;

    private async Task<IReadOnlyList<ServerTrustPin>> ReadKnownServersAsync(CancellationToken cancellationToken)
    {
        var pins = await credentialStore.LoadTrustPinsAsync(cancellationToken).ConfigureAwait(false);
        RegisterKnownServers(pins);
        return pins;
    }

    private void RegisterKnownServers(IEnumerable<ServerTrustPin> pins)
    {
        if (appApi is not IServerTrustReceiver receiver) return;
        foreach (var pin in pins)
        {
            if (!pin.Retired) receiver.Trust(pin.Address, pin.InstanceId, pin.IdentityKey);
            else if (appApi is IServerTrustTransitionReceiver transition)
                transition.TrustHistoricalIdentity(pin.Address, pin.InstanceId, pin.IdentityKey);
        }
    }

    /// <summary>Checks the current peer against durable pins before allowing any credential exchange.</summary>
    private async Task<ServerInfoResponse> VerifyServerAsync(Uri address, CancellationToken cancellationToken,
        ServerInfoResponse? preview = null, Guid? expectedInstance = null, bool firstUse = false,
        StoredServerContext? expectedContext = null)
    {
        address = ServerContext.NormalizeAddress(address);
        var pins = await ReadKnownServersAsync(cancellationToken).ConfigureAwait(false);
        var info = await appApi.GetServerInfoAsync(address, cancellationToken).ConfigureAwait(false);
        if (info.InstanceId == Guid.Empty || info.ProtocolVersion != ProtocolConstants.ApiVersion ||
            string.IsNullOrWhiteSpace(info.IdentityKey) || !info.SetupRequired && string.IsNullOrWhiteSpace(info.Name) ||
            info.Capabilities is null || info.Capabilities.Any(string.IsNullOrWhiteSpace))
            throw new AppApiException(AppApiError.InvalidResponse);
        if (expectedInstance is { } expected && expected != info.InstanceId ||
            preview is not null && (preview.InstanceId != info.InstanceId || preview.IdentityKey != info.IdentityKey))
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
        var candidate = ServerTrustPin.Create(address, info.InstanceId, info.IdentityKey);
        ServerTrustPin.RequireCompatible(pins, candidate);
        var contexts = expectedContext is null
            ? await credentialStore.LoadAsync(cancellationToken).ConfigureAwait(false)
            : [expectedContext];
        if (contexts.Any(context =>
                (context.InstanceId == candidate.InstanceId || context.ServerAddress == address &&
                    !context.IsRetired(pins)) &&
                (context.InstanceId != candidate.InstanceId || context.ServerIdentityKey != candidate.IdentityKey)))
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
        var known = pins.Any(pin => pin.InstanceId == candidate.InstanceId);
        if (!known && contexts.Any(context => context.InstanceId == candidate.InstanceId ||
                context.ServerAddress == address && !context.IsRetired(pins)))
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
        if (!known && !firstUse)
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
        if (!known)
        {
            await credentialStore.SaveTrustPinsAsync([candidate], cancellationToken).ConfigureAwait(false);
            RegisterKnownServers([candidate]);
        }
        return info;
    }

    /// <summary>Finishes confirmed replacements after a restart. A profile in use at another origin wins.</summary>
    public async Task<IReadOnlyList<(ServerTrustPin Pin, Guid UserId)>> ForgetReplacedProfilesAsync(CancellationToken token)
    {
        await _storeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var pins = await credentialStore.LoadTrustPinsAsync(token).ConfigureAwait(false);
            if (!pins.Any(pin => pin.Retired)) return [];
            var contexts = await LoadNormalizedAsync(token).ConfigureAwait(false);
            var removed = contexts.Where(item => item.IsRetired(pins)).ToDictionary(item => item.InstanceId, item => item.UserId);
            if (removed.Count > 0)
            {
                contexts.RemoveAll(item => removed.ContainsKey(item.InstanceId));
                await credentialStore.SaveAsync(contexts, token).ConfigureAwait(false);
            }
            var retained = contexts.Select(item => item.InstanceId).ToHashSet();
            return [.. pins.Where(pin => pin.Retired && !retained.Contains(pin.InstanceId))
                .Select(pin => (pin, removed.GetValueOrDefault(pin.InstanceId)))];
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Validates a transport observation before showing an explicit trust replacement offer.</summary>
    public async Task<ServerTrustChange?> PrepareServerTrustChangeAsync(ServerTrustChange observation,
        CancellationToken cancellationToken = default)
    {
        var pins = await credentialStore.LoadTrustPinsAsync(cancellationToken).ConfigureAwait(false);
        if (!IsCurrentChange(observation, pins)) return null;
        var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
        return observation with
        {
            PreviousUserId = PreviousUserId(observation.Previous, contexts),
            CanReplace = CanReplace(observation, pins, contexts) && appApi is IServerTrustTransitionReceiver
        };
    }

    /// <summary>Rechecks the same signed peer, retires its old scope, and enables a fresh scope only after durable replacement.</summary>
    public Task ConfirmServerTrustChangeAsync(ServerTrustChange review, CancellationToken cancellationToken = default) =>
        AtAddressAsync(review.Previous.Address, async () =>
        {
            if (!review.CanReplace || appApi is not IServerTrustTransitionReceiver transition)
                throw Changed();
            await _storeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var pins = await credentialStore.LoadTrustPinsAsync(cancellationToken).ConfigureAwait(false);
                var contexts = await LoadNormalizedAsync(cancellationToken).ConfigureAwait(false);
                if (!IsCurrentChange(review, pins) || !CanReplace(review, pins, contexts) ||
                    review.PreviousUserId != PreviousUserId(review.Previous, contexts)) throw Changed();

                // The ordinary anonymous discovery must reject this exact proposed peer once again.
                // A different key, address, invalid signature, timeout, or restored old peer cannot commit.
                try
                {
                    await appApi.GetServerInfoAsync(review.Previous.Address, cancellationToken).ConfigureAwait(false);
                    throw Changed();
                }
                catch (AppApiException error) when (error.TrustChange is { } proven &&
                    proven.Previous == review.Previous && proven.Candidate == review.Candidate)
                {
                    // No application bytes were sent on the rejected peer's verified Noise stream.
                }

                cancellationToken.ThrowIfCancellationRequested();
                transition.BeginTrustChange(review);
                try
                {
                    await credentialStore.ReplaceServerTrustAsync(review.Previous, review.Candidate, cancellationToken)
                        .ConfigureAwait(false);
                    // The old route and all of its capabilities remain retired. Publication changes
                    // only the new scope, so stale requests cannot inherit the changed address.
                    AdvanceRevision(review.Previous.Address);
                    foreach (var pair in _runtimeContexts.ToArray())
                    {
                        if (pair.Key.ServerAddress != review.Previous.Address) continue;
                        pair.Value.Disconnect();
                        pair.Value.SetAutoConnect(false);
                        ForgetRuntimeContext(pair.Value);
                    }
                    transition.CompleteTrustChange(review);
                    return true;
                }
                catch
                {
                    transition.AbortTrustChange(review);
                    throw;
                }
            }
            finally { _storeGate.Release(); }
        }, cancellationToken);

    private static bool IsCurrentChange(ServerTrustChange change, IReadOnlyList<ServerTrustPin> pins) =>
        !change.Previous.Retired && !change.Candidate.Retired &&
        change.Previous.Address == change.Candidate.Address &&
        change.Previous.IdentityKey != change.Candidate.IdentityKey &&
        pins.Contains(change.Previous);

    private static Guid PreviousUserId(ServerTrustPin previous, IReadOnlyList<StoredServerContext> contexts) =>
        contexts.FirstOrDefault(item => item.InstanceId == previous.InstanceId && item.ServerAddress == previous.Address &&
            item.ServerIdentityKey == previous.IdentityKey)?.UserId ?? Guid.Empty;

    private static bool CanReplace(ServerTrustChange change, IReadOnlyList<ServerTrustPin> pins,
        IReadOnlyList<StoredServerContext> contexts) =>
        change.Previous.InstanceId != change.Candidate.InstanceId &&
        change.Previous.IdentityKey != change.Candidate.IdentityKey &&
        !pins.Any(pin => pin.InstanceId == change.Candidate.InstanceId || pin.IdentityKey == change.Candidate.IdentityKey) &&
        !contexts.Any(context => context.InstanceId == change.Candidate.InstanceId ||
            context.ServerAddress == change.Previous.Address && !context.IsRetired(pins) &&
            (context.InstanceId != change.Previous.InstanceId || context.ServerIdentityKey != change.Previous.IdentityKey));

    private static AppApiException Changed() => new(AppApiError.RequestFailed, "ServerIdentityMismatch");
}
