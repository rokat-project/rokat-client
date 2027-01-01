using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Synchronizes profile-owned channel state while leaving installation-specific presentation local.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _pendingChannelMutes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> _pendingReadPositions = new();
    private readonly HashSet<ProfileRequest> _profileRequests = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _channelMuteGates = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _knownProfileMuteScopes = new();
    private readonly ProfileSnapshot _readSnapshot = new("Read");
    private readonly ProfileSnapshot _muteSnapshot = new("Mute");
    private readonly ProfileSnapshot _routingSnapshot = new("Routing");
    private readonly Lock _routingGate = new();
    private long _routingRevision;
    private Guid? _routingDevice;
    public DeviceNotificationMode DeviceNotificationMode => _notifications.DeviceMode;

    /// <summary>Raised after this device's server-authoritative notification routing changes.</summary>
    public event Action<TextChannelCoordinator>? DeviceNotificationRoutingChanged;

    /// <summary>Invalidates a displayed device list even when the local routing mode stayed the same.</summary>
    public event Action? NotificationDevicesChanged;

    /// <summary>Raised after a shared channel or topic mute is applied from the server or local selection.</summary>
    public event Action<TextChannelCoordinator, Guid, bool>? ProfileChannelMuteChanged;

    /// <summary>Serializes one profile setting with its writes and remembers which connection loaded it.</summary>
    private sealed class ProfileSnapshot(string name)
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly string Name = name;
        internal long Generation = -1;
    }

    /// <summary>Keeps resets only for requests that could still return state from before the reset.</summary>
    private sealed class ProfileRequest(TextChannelCoordinator owner, bool mute) : IDisposable
    {
        private HashSet<Guid>? _ignored;

        public void Reset(Guid scopeId, bool deleted)
        {
            if (deleted || !mute) (_ignored ??= []).Add(scopeId);
        }

        public bool IsCurrent(Guid scopeId) => _ignored?.Contains(scopeId) != true;

        public void Dispose()
        {
            lock (owner._scopeGate) owner._profileRequests.Remove(this);
        }
    }

    private ProfileRequest BeginProfileRequest(bool mute)
    {
        var request = new ProfileRequest(this, mute);
        lock (_scopeGate) _profileRequests.Add(request);
        return request;
    }

    private bool ProfileNotificationSettingsLoaded
    {
        get
        {
            var generation = Volatile.Read(ref _connectionGeneration);
            return Volatile.Read(ref _muteSnapshot.Generation) == generation &&
                   Volatile.Read(ref _routingSnapshot.Generation) == generation;
        }
    }

    internal async Task RetryPendingProfileSettingsAsync(CancellationToken cancellationToken)
    {
        // A slow or failed read-position request cannot hold up notification preferences or heartbeats.
        await Task.WhenAll(
            RefreshSnapshotAsync(_readSnapshot, RefreshProfileReadPositionsAsync, cancellationToken),
            RefreshSnapshotAsync(_muteSnapshot, RefreshProfileChannelPreferencesAsync, cancellationToken),
            RefreshSnapshotAsync(_routingSnapshot, RefreshDeviceRoutingAsync, cancellationToken)).ConfigureAwait(false);
        await RetryPendingProfileWritesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshSnapshotAsync(ProfileSnapshot snapshot, Func<long, CancellationToken, Task> load,
        CancellationToken cancellationToken, bool force = false)
    {
        var generation = Volatile.Read(ref _connectionGeneration);
        if (!force && Volatile.Read(ref snapshot.Generation) == generation) return;
        await snapshot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _connectionGeneration) ||
                !force && snapshot.Generation == generation) return;
            Volatile.Write(ref snapshot.Generation, -1);
            await load(generation, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref snapshot.Generation, generation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ClientFailureDiagnostics.Record(exception, "Text.ProfileSync", stage: snapshot.Name,
                failureCode: "ProfileStateUnavailable");
        }
        finally
        {
            snapshot.Gate.Release();
        }
    }

    private void ResetScopeProfile(Guid scopeId, bool deleted)
    {
        // A history rollback preserves mute preferences. A deleted scope can be recreated with the same ID.
        foreach (var request in _profileRequests) request.Reset(scopeId, deleted);
        _pendingReadPositions.TryRemove(scopeId, out _);
        if (deleted)
        {
            _pendingChannelMutes.TryRemove(scopeId, out _);
            _knownProfileMuteScopes.TryRemove(scopeId, out _);
            _notifications.SetMuted(Context, scopeId, false);
            _notifications.Clear(Context, scopeId);
        }
        ReadPositionReset?.Invoke(scopeId);
    }

    private async Task RefreshProfileReadPositionsAsync(long generation, CancellationToken cancellationToken)
    {
        using var request = BeginProfileRequest(mute: false);
        var positions = await _api.GetProfileReadPositionsAsync(_serverAddress, _accessToken, cancellationToken)
            .ConfigureAwait(false);
        var serverPositions = positions.Where(position => position.ScopeId != Guid.Empty && position.Sequence >= 0)
            .GroupBy(position => position.ScopeId).ToDictionary(group => group.Key,
                group => group.Max(position => position.Sequence));
        var changedScopes = new List<Guid>();
        lock (_scopeGate)
        {
            if (generation != Volatile.Read(ref _connectionGeneration)) return;
            foreach (var (scopeId, sequence) in serverPositions)
            {
                if (!request.IsCurrent(scopeId) ||
                    sequence <= _unread.GetReadSequence(scopeId)) continue;
                _unread.MarkRead(scopeId, sequence);
                changedScopes.Add(scopeId);
            }
            foreach (var (channelId, sequence) in _unread.GetReadPositions())
                if (request.IsCurrent(channelId) && IsProfileSyncScopeReadable(channelId) &&
                    sequence > serverPositions.GetValueOrDefault(channelId))
                    _pendingReadPositions.AddOrUpdate(channelId, sequence, (_, previous) => Math.Max(previous, sequence));
        }
        PublishReadPositionChanges(changedScopes);
    }

    private async Task FlushPendingReadPositionAsync(Guid scopeId, CancellationToken cancellationToken)
    {
        using var request = BeginProfileRequest(mute: false);
        long sequence;
        lock (_scopeGate)
        {
            if (!request.IsCurrent(scopeId) || !_pendingReadPositions.TryGetValue(scopeId, out sequence) ||
                !IsProfileSyncScopeReadable(scopeId)) return;
        }
        try
        {
            var effective = await _api.UpdateProfileReadPositionAsync(_serverAddress, _accessToken,
                new UpdateProfileReadPositionRequest(Guid.NewGuid(), scopeId, sequence), cancellationToken)
                .ConfigureAwait(false);
            lock (_scopeGate)
            {
                if (!request.IsCurrent(scopeId) ||
                    effective.ScopeId != scopeId || effective.Sequence < 0) return;
                if (effective.Sequence >= sequence)
                    ((ICollection<KeyValuePair<Guid, long>>)_pendingReadPositions)
                        .Remove(new KeyValuePair<Guid, long>(scopeId, sequence));
                if (effective.Sequence <= _unread.GetReadSequence(scopeId) || !IsProfileSyncScopeReadable(scopeId)) return;
                _unread.MarkRead(scopeId, effective.Sequence);
            }
            PublishReadPositionChanges([scopeId]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ClientFailureDiagnostics.Record(exception, "Text.ProfileSync", stage: "ReadPosition",
                failureCode: "ProfileReadPositionUnavailable");
        }
    }

    public async Task SetProfileChannelMutedAsync(Guid scopeId, bool isMuted,
        CancellationToken cancellationToken = default)
    {
        lock (_scopeGate)
        {
            if (!IsReadableChannel(scopeId)) return;
            _pendingChannelMutes[scopeId] = isMuted;
            ApplyProfileChannelMute(scopeId, isMuted);
        }
        if (!_transportConnected) return;
        await FlushPendingChannelMuteAsync(scopeId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns whether the latest server profile setting mutes this readable channel or topic.</summary>
    public bool IsProfileChannelMuted(Guid scopeId) => _notifications.IsMuted(Context, scopeId);

    /// <summary>Registers locally remembered mute choices so absent server preferences can clear stale local state.</summary>
    public void RegisterProfileMuteScopes(IEnumerable<Guid> scopeIds)
    {
        ArgumentNullException.ThrowIfNull(scopeIds);
        foreach (var scopeId in scopeIds)
            if (scopeId != Guid.Empty) _knownProfileMuteScopes.TryAdd(scopeId, 0);
    }

    private async Task RefreshProfileChannelPreferencesAsync(long generation, CancellationToken cancellationToken)
    {
        using var request = BeginProfileRequest(mute: true);
        var preferences = await _api.GetProfileChannelPreferencesAsync(_serverAddress, _accessToken,
            cancellationToken).ConfigureAwait(false);
        foreach (var preference in preferences)
            if (preference.ScopeId != Guid.Empty)
                ApplyIfCurrent(preference.ScopeId, preference.IsMuted);
        var returnedScopes = preferences.Select(preference => preference.ScopeId).ToHashSet();
        foreach (var scopeId in _knownProfileMuteScopes.Keys)
            if (!returnedScopes.Contains(scopeId)) ApplyIfCurrent(scopeId, false);
        return;

        void ApplyIfCurrent(Guid scopeId, bool isMuted)
        {
            lock (_scopeGate)
            {
                if (generation != _connectionGeneration || !request.IsCurrent(scopeId) ||
                    _pendingChannelMutes.ContainsKey(scopeId)) return;
                ApplyProfileChannelMute(scopeId, isMuted);
            }
        }
    }

    private async Task RefreshDeviceRoutingAsync(long generation, CancellationToken cancellationToken)
    {
        var observedRevision = Volatile.Read(ref _routingRevision);
        var devices = await _api.GetDevicesAsync(_serverAddress, _accessToken, cancellationToken)
            .ConfigureAwait(false);
        var current = devices.Devices.FirstOrDefault(device => device.IsCurrent);
        if (current is null || !Enum.IsDefined(current.NotificationMode))
            throw new InvalidDataException("Current device notification mode is missing or invalid.");
        var mode = current.NotificationMode;
        lock (_routingGate)
        {
            if (generation != Volatile.Read(ref _connectionGeneration)) return;
            if (_routingRevision != observedRevision) return;
            _routingDevice = current.DeviceId;
            ApplyDeviceRouting(mode, devices.ActiveDeviceId is null || devices.ActiveDeviceId == current.DeviceId);
        }
    }

    private void ApplyDeviceRouting(DeviceRoutingDto routing)
    {
        if (routing.DeviceId == Guid.Empty || !Enum.IsDefined(routing.Mode) || routing.Revision <= 0) return;
        lock (_routingGate)
        {
            if (routing.Revision <= _routingRevision ||
                _routingDevice is { } own && routing.DeviceId != own) return;
            _routingDevice = routing.DeviceId;
            _routingRevision = routing.Revision;
            ApplyDeviceRouting(routing.Mode, routing.ActiveDeviceId is null ||
                                             routing.ActiveDeviceId == routing.DeviceId);
        }
    }

    private void ApplyDeviceRouting(DeviceNotificationMode mode, bool isActiveDevice)
    {
        var changed = DeviceNotificationMode != mode || _notifications.IsActiveDevice != isActiveDevice;
        _notifications.SetDeviceRouting(mode, isActiveDevice);
        if (changed) DeviceNotificationRoutingChanged?.Invoke(this);
    }

    private async Task FlushPendingChannelMuteAsync(Guid scopeId, CancellationToken cancellationToken)
    {
        var gate = _channelMuteGates.GetOrAdd(scopeId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (_pendingChannelMutes.ContainsKey(scopeId))
            {
                await _muteSnapshot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var request = BeginProfileRequest(mute: true);
                    bool value;
                    lock (_scopeGate)
                    {
                        if (!request.IsCurrent(scopeId) || !_pendingChannelMutes.TryGetValue(scopeId, out value) ||
                            !IsProfileSyncScopeReadable(scopeId)) return;
                    }
                    var saved = await _api.UpdateProfileChannelPreferenceAsync(_serverAddress, _accessToken,
                        new UpdateProfileChannelPreferenceRequest(Guid.NewGuid(), scopeId, value), cancellationToken)
                        .ConfigureAwait(false);
                    if (saved.ScopeId != scopeId) throw new AppApiException(AppApiError.InvalidResponse);
                    lock (_scopeGate)
                    {
                        if (!request.IsCurrent(scopeId)) continue;
                        var removed = ((ICollection<KeyValuePair<Guid, bool>>)_pendingChannelMutes)
                            .Remove(new KeyValuePair<Guid, bool>(scopeId, value));
                        if (removed) ApplyProfileChannelMute(scopeId, saved.IsMuted);
                    }
                }
                finally
                {
                    _muteSnapshot.Gate.Release();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void PublishReadPositionChanges(IEnumerable<Guid> scopeIds)
    {
        var changed = scopeIds.Distinct().ToArray();
        foreach (var scopeId in changed)
        {
            ChannelChanged?.Invoke(this, scopeId);
            if (_unread.GetForumParent(scopeId) is not { } forumId) continue;

            ChannelChanged?.Invoke(this, forumId);
            ForumChanged?.Invoke(this, forumId, scopeId);
        }
        if (changed.Length > 0) SnapshotChanged?.Invoke(this);
    }

    private bool IsProfileSyncScopeReadable(Guid scopeId) =>
        IsReadableChannel(scopeId) ||
        _unread.GetForumParent(scopeId) is { } forumId && IsReadableChannel(forumId);

    private void ApplyProfileChannelMute(Guid scopeId, bool isMuted)
    {
        _notifications.SetMuted(Context, scopeId, isMuted);
        if (isMuted)
        {
            NotificationBannersDisabled?.Invoke(this, scopeId);
            if (_channels.TryGetValue(scopeId, out var channel) && channel.Type == ChannelType.Forum)
                foreach (var topic in _notifications.GetTopicScopes(Context, scopeId))
                    NotificationBannersDisabled?.Invoke(this, topic);
        }
        ProfileChannelMuteChanged?.Invoke(this, scopeId, isMuted);
    }

    private async Task OnProfileSettingsChangedAsync(ProfileSettingsChangedNotice notice)
    {
        if (_disposed || State != TextConnectionState.Connected || notice is null) return;
        if (notice.ReadPosition is { ScopeId: var scopeId, Sequence: > 0 } position && scopeId != Guid.Empty)
        {
            bool changed, refresh;
            lock (_scopeGate)
            {
                changed = position.Sequence > _unread.GetReadSequence(scopeId);
                // A delayed notice has no room generation. Verify it before touching a new or missing scope.
                refresh = changed && (!IsProfileSyncScopeReadable(scopeId) ||
                                      _channels.GetValueOrDefault(scopeId)?.IsTemporary == true);
                if (changed && !refresh) _unread.MarkRead(scopeId, position.Sequence);
            }
            if (refresh)
                await RefreshSnapshotAsync(_readSnapshot, RefreshProfileReadPositionsAsync, _lifetime.Token,
                    force: true).ConfigureAwait(false);
            else if (changed) PublishReadPositionChanges([scopeId]);
        }

        if (notice.ChannelPreference is { } preference && preference.ScopeId != Guid.Empty)
        {
            await RefreshSnapshotAsync(_muteSnapshot, RefreshProfileChannelPreferencesAsync, _lifetime.Token,
                force: true).ConfigureAwait(false);
        }

        if (notice.Routing is { } routing)
        {
            ApplyDeviceRouting(routing);
        }
        else if (notice.RoutingChanged)
        {
            await RefreshSnapshotAsync(_routingSnapshot, RefreshDeviceRoutingAsync, _lifetime.Token,
                force: true).ConfigureAwait(false);
        }

        // Heartbeats carry a routing snapshot but do not invalidate the profile's list of destinations.
        if (notice.RoutingChanged) NotificationDevicesChanged?.Invoke();
    }

    public Task SetDeviceNotificationModeAsync(DeviceNotificationMode mode,
        CancellationToken cancellationToken = default) =>
        SetDeviceNotificationModeAsync(mode, null, cancellationToken);

    public async Task SetDeviceNotificationModeAsync(DeviceNotificationMode mode, Guid? targetDeviceId,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (targetDeviceId.HasValue && (mode != DeviceNotificationMode.ThisDeviceOnly || targetDeviceId == Guid.Empty))
            throw new ArgumentException("A notification target requires a single device.", nameof(targetDeviceId));
        if (!_transportConnected) throw new InvalidOperationException("The server is not connected.");
        var generation = Volatile.Read(ref _connectionGeneration);
        await _routingSnapshot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _connectionGeneration) || !_transportConnected)
                throw new InvalidOperationException("The connection changed.");
            var observed = Volatile.Read(ref _routingRevision);
            var saved = await _api.UpdateDeviceNotificationModeAsync(_serverAddress, _accessToken,
                new UpdateDeviceNotificationModeRequest(mode) { TargetDeviceId = targetDeviceId },
                cancellationToken).ConfigureAwait(false);
            lock (_routingGate)
            {
                if (_routingRevision == observed && generation == Volatile.Read(ref _connectionGeneration))
                    ApplyDeviceRouting(saved, _notifications.IsActiveDevice);
            }
        }
        finally
        {
            _routingSnapshot.Gate.Release();
        }
    }
}
