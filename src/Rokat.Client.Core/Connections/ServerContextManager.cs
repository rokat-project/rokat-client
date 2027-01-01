using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Owns the observable collection and independent operations for saved server contexts.</summary>
public sealed class ServerContextManager(ConnectionCoordinator coordinator, Action<Action>? dispatch = null)
    : INotifyPropertyChanged, IDisposable
{
    private readonly Dictionary<ServerContextKey, ServerContextEntry> _entries = [];
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly KeyedOperationGate<Uri> _lifecycleGates = new();
    private readonly Lock _retirementGate = new();
    private readonly HashSet<ServerContextKey> _retiredContexts = [];
    private readonly HashSet<(Guid InstanceId, Guid UserId)> _retiredProfiles = [];
    private int _pendingRestores;
    private bool _disposed;
    private bool _activeSelectionExplicit;

    public ObservableCollection<ServerContextEntry> Contexts { get; } = [];

    private readonly ConnectionCoordinator _coordinator =
        coordinator ?? throw new ArgumentNullException(nameof(coordinator));

    private readonly SynchronizationContext? _ownerContext = SynchronizationContext.Current;
    public ServerContextEntry? ActiveContext { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<ServerContextEntry>? ContextAdded;
    public event EventHandler<ServerContextEntry>? ContextRemoved;

    /// <summary>Hands an already authenticated first-launch session to the desktop without reconnecting or rotating credentials.</summary>
    public ServerContextEntry AdoptConnectedContext(ServerContext context)
    {
        ThrowIfDisposed();
        if (context.State != ServerContextState.Connected || string.IsNullOrWhiteSpace(context.SessionToken))
            throw new ArgumentException("An authenticated context is required.", nameof(context));
        ServerContextEntry? entry = null;
        OnOwnerContext(() =>
        {
            entry = Upsert(context, true, null);
            _activeSelectionExplicit = true;
            SetActiveCore(entry);
        });
        return entry!;
    }

    public Task<bool> AddDiscoveredAsync(ConnectionLink link, ServerInfoResponse info, string? displayName,
        CancellationToken cancellationToken) =>
        AddDiscoveredAsync(link, info, displayName, false, cancellationToken);

    /// <summary>Adds a checked server without selecting it, connecting it or changing existing credentials.</summary>
    public Task<bool> AddDiscoveredAsync(ConnectionLink link, ServerInfoResponse info, string? displayName = null,
        bool preserveListedAddress = false, CancellationToken cancellationToken = default)
    {
        return WithAddressGateAsync(
            ServerContext.NormalizeAddress(link.ServerAddress),
            async () =>
            {
                var result = await _coordinator.SaveDiscoveredServerAsync(link, info, displayName,
                    preserveListedAddress,
                    cancellationToken).ConfigureAwait(false);
                if (!result.Added) return false;
                // A new route for a known server must authenticate before it can replace or unhide the old tab.
                if (result.Context.ServerAddress != ServerContext.NormalizeAddress(link.ServerAddress)) return true;
                await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!await _coordinator.IsCurrentVisibleContextAsync(result.Context, cancellationToken)
                            .ConfigureAwait(false))
                        return false;
                    OnOwnerContext(() =>
                    {
                        AllowRestore(new ServerContextKey(result.Context.InstanceId, result.Context.ServerAddress));
                        Upsert(result.Context, result.Context.AutoConnect, null,
                            true);
                    });
                }
                finally
                {
                    _operationGate.Release();
                }

                return true;
            }, cancellationToken);
    }

    /// <summary>Reflects atomically imported connections without opening a session or overriding a newer local connection.</summary>
    public async Task ApplyNetworkProjectionAsync(IReadOnlyList<StoredServerContext> changes, CancellationToken token)
    {
        if (changes.Count == 0) return;
        await _operationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var stored in changes)
            {
                var context = ServerContext.FromStored(stored);
                if (await _coordinator.IsCurrentVisibleContextAsync(context, token).ConfigureAwait(false) == stored.Hidden)
                    continue;
                OnOwnerContext(() =>
                {
                    var key = new ServerContextKey(stored.InstanceId, stored.ServerAddress);
                    if (stored.Hidden)
                    {
                        if (_entries.TryGetValue(key, out var old) && old.Context.UserId == stored.UserId)
                            RemoveVisibleEntry(old);
                    }
                    else if (_entries.TryGetValue(key, out var current))
                    {
                        if (current.UserId != stored.UserId)
                        {
                            if (current.UserId == Guid.Empty && current is { IsConnected: false, Context.ProfileSecret: null })
                                current.Update(context, stored.AutoConnect, null);
                            else if (NetworkBookmark.IsUnjoined(stored))
                            {
                                // Retire the old account and its subscriptions before showing the bookmark.
                                RemoveVisibleEntry(current);
                                AllowRestore(key);
                                Upsert(context, false, null, true);
                                EnsureActiveContext();
                            }
                            return;
                        }
                        current.Context.SetDisplayName(context.DisplayName);
                        current.Context.SetServerName(context.ServerName);
                        current.Update(current.Context, current.IsEnabled, current.ErrorCode);
                    }
                    else
                    {
                        AllowRestore(key);
                        Upsert(context, stored.AutoConnect, null, true);
                        EnsureActiveContext();
                    }
                });
            }
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>Updates only the matching server's presentation without replacing its active credentials.</summary>
    public void UpdateServerName(ServerContextKey key, string name)
    {
        if (!_entries.TryGetValue(key, out var entry) || string.IsNullOrWhiteSpace(name)) return;
        OnOwnerContext(() =>
        {
            entry.Context.SetServerName(name);
            entry.Update(entry.Context, entry.IsEnabled, entry.ErrorCode);
        });
    }

    /// <summary>Persists the configured name and removes pending setup from the matching saved server.</summary>
    public Task<bool> SaveCompletedServerSetupAsync(ServerContextKey key, string serverName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_entries.TryGetValue(key, out var entry)) return Task.FromResult(false);
        return WithAddressGateAsync(key.ServerAddress, async () =>
        {
            if (!_entries.TryGetValue(key, out var currentEntry) || !ReferenceEquals(entry, currentEntry)) return false;
            try
            {
                await _coordinator.SaveCompletedServerSetupAsync(entry.Context, serverName, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                OnOwnerContext(() => entry.Update(entry.Context, entry.IsEnabled, entry.ErrorCode));
            }

            return true;
        }, cancellationToken);
    }

    /// <summary>Restores every persisted context and preserves independent result states.</summary>
    public Task<IReadOnlyList<ServerContextEntry>> RestoreAsync(CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(null, cancellationToken);
    }

    /// <summary>Publishes contexts and runs each follow-up on the owning UI context as soon as its server finishes.</summary>
    public Task<IReadOnlyList<ServerContextEntry>> RestoreAsync(Func<ServerContextEntry, Task> onRestored,
        CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(onRestored, cancellationToken);
    }

    public Task<IReadOnlyList<ServerContextEntry>> RestoreSavedAsync(
        Func<ServerContextEntry, Task> onRestored, Func<StoredServerContext, bool> autoConnect,
        CancellationToken cancellationToken,
        Action? onReadyToConnect = null)
    {
        return RestoreCoreAsync(onRestored, cancellationToken, autoConnect, true,
            onReadyToConnect);
    }

    private async Task<IReadOnlyList<ServerContextEntry>> RestoreCoreAsync(Func<ServerContextEntry, Task>? onRestored,
        CancellationToken cancellationToken, Func<StoredServerContext, bool>? autoConnect = null,
        bool publishSaved = false, Action? onReadyToConnect = null)
    {
        ThrowIfDisposed();
        lock (_retirementGate)
        {
            _pendingRestores++;
        }

        try
        {
            return await RestoreRegisteredAsync(onRestored, autoConnect, publishSaved, onReadyToConnect,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_retirementGate)
            {
                if (--_pendingRestores == 0)
                {
                    _retiredContexts.Clear();
                    _retiredProfiles.Clear();
                }
            }
        }
    }

    private async Task<IReadOnlyList<ServerContextEntry>> RestoreRegisteredAsync(
        Func<ServerContextEntry, Task>? onRestored, Func<StoredServerContext, bool>? autoConnect,
        bool publishSaved, Action? onReadyToConnect, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var entries = new ConcurrentBag<ServerContextEntry>();

        if (!publishSaved)
            await _coordinator.RestoreAsync(PublishRestoredAsync, autoConnect ?? (stored => stored.AutoConnect),
                cancellationToken).ConfigureAwait(false);
        else
            await _coordinator.RestoreSavedAsync(PublishSavedAsync, PublishRestoredAsync,
                    autoConnect ?? (stored => stored.AutoConnect), cancellationToken)
                .ConfigureAwait(false);
        return [.. entries];

        async Task PublishSavedAsync(IReadOnlyList<ConnectionRestoreResult> results, bool reconciled)
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                OnOwnerContext(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var result in results)
                    {
                        var context = result.Context;
                        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
                        if (IsRetired(key, context.UserId) || _coordinator.IsSuperseded(context) ||
                            (_entries.TryGetValue(key, out var existing) && existing.IsConnected)) continue;
                        Upsert(context, false, null,
                            result.IdentityVerified);
                    }

                    EnsureActiveContext();
                    if (reconciled) onReadyToConnect?.Invoke();
                });
            }
            finally
            {
                _operationGate.Release();
            }
        }

        async Task PublishRestoredAsync(ConnectionRestoreResult result)
        {
            ServerContextEntry? entry = null;
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                OnOwnerContext(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var context = result.Context;
                    if (IsRetired(new ServerContextKey(context.InstanceId, context.ServerAddress),
                            context.UserId) || _coordinator.IsSuperseded(context)) return;
                    entry = Upsert(context, context.AutoConnect, result.ErrorCode,
                        result.IdentityVerified);
                    entries.Add(entry);
                    EnsureActiveContext();
                });
            }
            finally
            {
                _operationGate.Release();
            }

            if (entry is not null && onRestored is not null)
            {
                Task? followup = null;
                OnOwnerContext(() => followup = onRestored(entry));
                await followup!.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Connects or re-enables one server context and makes it the active context.</summary>
    public Task<ServerContextEntry> ConnectAsync(ConnectionLink link, string? serverPassword,
        string? displayName = null, CancellationToken cancellationToken = default)
    {
        return ConnectAsync(link, serverPassword, displayName, null, cancellationToken);
    }

    /// <summary>Connects with discovery already verified during this link activation.</summary>
    private Task<ServerContextEntry> ConnectAsync(ConnectionLink link, string? serverPassword,
        string? displayName, ServerInfoResponse? verifiedInfo, CancellationToken cancellationToken = default)
        => ConnectAsync(link, serverPassword, displayName, verifiedInfo, activate: true, cancellationToken);

    /// <summary>Allows a navigation request to prepare a session before selecting its destination.</summary>
    public Task<ServerContextEntry> ConnectAsync(ConnectionLink link, string? serverPassword,
        string? displayName, ServerInfoResponse? verifiedInfo, bool activate, CancellationToken cancellationToken)
    {
        var connectionFence = _coordinator.CaptureConnectionFence(link.ServerAddress);
        return WithAddressGateAsync(ServerContext.NormalizeAddress(link.ServerAddress),
            () => ConnectCoreAsync(link, serverPassword, displayName, verifiedInfo, activate, connectionFence, cancellationToken),
            cancellationToken);
    }

    private async Task<ServerContextEntry> ConnectCoreAsync(ConnectionLink link, string? serverPassword,
        string? displayName, ServerInfoResponse? verifiedInfo, bool activate, ServerRouteFence? connectionFence, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var context = await _coordinator.ConnectWithFenceAsync(link, serverPassword, displayName, verifiedInfo,
            connectionFence, cancellationToken);
        try
        {
            await _operationGate.WaitAsync(cancellationToken);
            try
            {
                if (!context.AutoConnect || context.Session is null)
                    throw new OperationCanceledException("The server context was retired.");
                ServerContextEntry? entry = null;
                OnOwnerContext(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AllowRestore(new ServerContextKey(context.InstanceId, context.ServerAddress));
                    entry = Upsert(context, true, null);
                    if (!activate) return;
                    _activeSelectionExplicit = true;
                    SetActiveCore(entry);
                });
                return entry!;
            }
            finally
            {
                _operationGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _coordinator.DisconnectAsync(context, cleanup.Token);
            throw;
        }
    }

    /// <summary>Obtains HTTP-only access for a still-saved server context.</summary>
    internal Task<string> GetNewsAccessTokenAsync(ServerContextEntry entry, CancellationToken cancellationToken) =>
        WithAddressGateAsync(entry.ServerAddress, () =>
        {
            var current = RequireTracked(entry).Context;
            return _coordinator.GetNewsAccessTokenAsync(current, cancellationToken);
        }, cancellationToken);

    /// <summary>Retries one saved session after fresh instance discovery.</summary>
    public Task<ServerContextEntry> RecoverAsync(ServerContextEntry entry,
        CancellationToken cancellationToken = default)
    {
        return WithAddressGateAsync(entry.ServerAddress, async () =>
        {
            var tracked = RequireTracked(entry);
            if (!tracked.IsEnabled) throw new InvalidOperationException("The server context is disabled.");
            var result = await _coordinator.RecoverAsync(tracked.Context, cancellationToken).ConfigureAwait(false);
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                OnOwnerContext(() => tracked.Update(result.Context, result.Context.AutoConnect,
                    result.ErrorCode));
            }
            finally
            {
                _operationGate.Release();
            }

            return tracked;
        }, cancellationToken);
    }

    /// <summary>Stops using a session after the server rejects its key.</summary>
    public Task RejectSessionAsync(ServerContextEntry entry, ServerContext expectedContext, string reason,
        CancellationToken cancellationToken = default) =>
        WithAddressGateAsync(entry.ServerAddress, async () =>
        {
            if (!ReferenceEquals(entry.Context, expectedContext) || !_entries.TryGetValue(entry.Key, out var tracked) ||
                !ReferenceEquals(tracked, entry)) return false;
            if (!await _coordinator.RejectSessionAsync(expectedContext, reason, cancellationToken)
                    .ConfigureAwait(false))
                return false;
            await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                OnOwnerContext(() => tracked.Update(expectedContext, expectedContext.AutoConnect, reason));
                return true;
            }
            finally
            {
                _operationGate.Release();
            }
        }, cancellationToken);

    /// <summary>Selects a context without changing any background connection.</summary>
    public bool TrySetActive(ServerContextKey key)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        if (!_entries.TryGetValue(key, out var entry)) return false;
        OnOwnerContext(() =>
        {
            _activeSelectionExplicit = true;
            SetActiveCore(entry);
        });
        return true;
    }

    /// <summary>Retires the visible context after the reviewed replacement has been committed locally.</summary>
    public Task ConfirmServerTrustChangeAsync(ServerTrustChange review, CancellationToken cancellationToken = default) =>
        WithAddressGateAsync(review.Previous.Address, async () =>
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _coordinator.ConfirmServerTrustChangeAsync(review, cancellationToken).ConfigureAwait(false);
                // Publication is committed; retire exactly the old entry even if the window is closing.
                OnOwnerContext(() =>
                {
                    var key = new ServerContextKey(review.Previous.InstanceId, review.Previous.Address);
                    if (!_entries.TryGetValue(key, out var entry)) return;
                    entry.Context.Disconnect();
                    entry.Context.SetAutoConnect(false);
                    RemoveVisibleEntry(entry);
                });
                return true;
            }
            finally { _operationGate.Release(); }
        }, cancellationToken);

    /// <summary>Disconnects a context, clears its session and disables automatic restore.</summary>
    public Task DisableAsync(ServerContextEntry entry, CancellationToken cancellationToken = default)
    {
        return WithAddressGateAsync(entry.ServerAddress, async () =>
        {
            await DisableCoreAsync(entry, cancellationToken);
            return true;
        }, cancellationToken);
    }

    private async Task DisableCoreAsync(ServerContextEntry entry, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var tracked = RequireTracked(entry);
        await _coordinator.DisconnectAsync(tracked.Context, cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            OnOwnerContext(() =>
            {
                tracked.Update(tracked.Context, false, null);
                if (ReferenceEquals(ActiveContext, tracked))
                    SetActiveCore(Contexts.FirstOrDefault(item => item.IsConnected));
            });
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Hides a server from the saved list while retaining its reusable profile credential.</summary>
    public Task HideAsync(ServerContextEntry entry, CancellationToken cancellationToken = default)
    {
        return HideCoreAsync(entry, cancellationToken);
    }

    private async Task HideCoreAsync(ServerContextEntry entry, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            OnOwnerContext(() => RequireTracked(entry));
            await _coordinator.HideAsync(entry.Context, cancellationToken).ConfigureAwait(false);
            OnOwnerContext(() => RemoveVisibleEntry(entry));
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Waits for pending server hides and their remote cleanup before disposing shared stores.</summary>
    public Task WaitForPendingLogoutsAsync() => _coordinator.WaitForPendingLogoutsAsync();

    /// <summary>Deletes the profile from its verified server and removes the local entry after confirmation.</summary>
    public Task DeleteProfileAsync(ServerContextEntry entry, CancellationToken cancellationToken = default)
    {
        return WithAddressGateAsync(entry.ServerAddress, async () =>
        {
            ThrowIfDisposed();
            await _operationGate.WaitAsync(cancellationToken);
            try
            {
                OnOwnerContext(() => RequireTracked(entry));
                var instanceId = entry.InstanceId;
                var userId = entry.UserId;
                var profileSecret = entry.Context.ProfileSecret;
                await _coordinator.DeleteProfileAsync(entry.Context, cancellationToken).ConfigureAwait(false);
                lock (_retirementGate)
                {
                    if (_pendingRestores > 0 && userId != Guid.Empty)
                        _retiredProfiles.Add((instanceId, userId));
                }

                OnOwnerContext(() =>
                {
                    var aliases = Contexts.Where(candidate => candidate.InstanceId == instanceId &&
                                                              candidate.UserId == userId &&
                                                              candidate.Context.ProfileSecret == profileSecret)
                        .ToArray();
                    foreach (var alias in aliases) RemoveVisibleEntry(alias);
                });
                return true;
            }
            finally
            {
                _operationGate.Release();
            }
        }, cancellationToken);
    }

    private void RemoveVisibleEntry(ServerContextEntry entry)
    {
        Contexts.Remove(entry);
        _entries.Remove(entry.Key);
        Retire(entry.Key);
        if (ReferenceEquals(ActiveContext, entry)) SetActiveCore(null);
        ContextRemoved?.Invoke(this, entry);
        EnsureActiveContext();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _operationGate.Dispose();
    }

    private ServerContextEntry Upsert(ServerContext context, bool isEnabled, string? errorCode,
        bool replaceMatches = false)
    {
        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
        if (replaceMatches || context.State == ServerContextState.Connected)
            foreach (var stale in Contexts.Where(entry => entry.Key != key &&
                                                          ConnectionCoordinator.MatchesServer(entry.InstanceId,
                                                              entry.ServerAddress, context.InstanceId,
                                                              context.ServerAddress)).ToArray())
            {
                _entries.Remove(stale.Key);
                Retire(stale.Key);
                stale.Context.Disconnect();
                stale.Context.SetAutoConnect(false);
                Contexts.Remove(stale);
                if (ReferenceEquals(ActiveContext, stale)) SetActiveCore(null);
                ContextRemoved?.Invoke(this, stale);
            }

        if (_entries.TryGetValue(key, out var existing))
        {
            existing.Update(context, isEnabled, errorCode);
            return existing;
        }

        var entry = new ServerContextEntry(context, isEnabled, errorCode);
        _entries.Add(key, entry);
        Contexts.Add(entry);
        ContextAdded?.Invoke(this, entry);
        return entry;
    }

    private ServerContextEntry RequireTracked(ServerContextEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_entries.TryGetValue(entry.Key, out var tracked) || !ReferenceEquals(tracked, entry))
            throw new InvalidOperationException("The server context is not managed by this instance.");
        return tracked;
    }

    private void EnsureActiveContext()
    {
        if (ActiveContext is not null && _entries.ContainsValue(ActiveContext) &&
            (_activeSelectionExplicit || ActiveContext.IsConnected || !Contexts.Any(item => item.IsConnected))) return;
        SetActiveCore(Contexts.FirstOrDefault(item => item.IsConnected) ?? Contexts.FirstOrDefault());
    }

    private void SetActiveCore(ServerContextEntry? entry)
    {
        if (ReferenceEquals(ActiveContext, entry)) return;
        ActiveContext?.SetActive(false);
        ActiveContext = entry;
        ActiveContext?.SetActive(true);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveContext)));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void OnOwnerContext(Action action)
    {
        if (dispatch is not null)
        {
            dispatch(action);
            return;
        }

        if (_ownerContext is null || ReferenceEquals(SynchronizationContext.Current, _ownerContext)) action();
        else _ownerContext.Send(_ => action(), null);
    }

    private async Task<T> WithAddressGateAsync<T>(Uri address, Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var lease = await _lifecycleGates.EnterAsync(address, cancellationToken);
        return await operation();
    }

    private bool IsRetired(ServerContextKey key, Guid userId)
    {
        lock (_retirementGate)
        {
            return _retiredContexts.Contains(key) || _retiredProfiles.Contains((key.InstanceId, userId));
        }
    }

    private void Retire(ServerContextKey key)
    {
        // Tombstones only protect results already being restored; future restores load the updated vault.
        lock (_retirementGate)
        {
            if (_pendingRestores > 0)
                _retiredContexts.Add(key);
        }
    }

    private void AllowRestore(ServerContextKey key)
    {
        lock (_retirementGate)
        {
            _retiredContexts.Remove(key);
        }
    }
}
