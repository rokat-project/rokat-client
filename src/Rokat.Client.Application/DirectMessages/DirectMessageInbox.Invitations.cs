using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Realtime;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Tracks transient server side arbitration for incoming calls and file offers.</summary>
internal sealed partial class DirectMessageInbox
{
    private const int MaxInvitationReadsPerCycle = 8;
    private const int NewInvitationReadPriority = 4;
    private const long InvitationCheckInterval = 5_000;
    private const long EphemeralUnavailableLifetime = 180_000;
    private const long PendingFileOfferLifetime = 60_000;
    private static readonly TimeSpan PendingCallLifetime = TimeSpan.FromHours(25);

    private sealed record PendingFileOffer(DirectMessageSignalNotice Route, DirectMessageFileSignal Signal);

    private sealed record TrackedInvitation(long Started, DirectOperation? MissedCall, long NextCheck = 0,
        long UnavailableSince = 0, int UnavailableCount = 0, bool IsNew = false,
        DirectCallSignalArrival? Incoming = null, PendingFileOffer? File = null);
    private readonly ConcurrentDictionary<Guid, TrackedInvitation> _invitations = new();
    private long _nextInvitationCheck;
    private readonly ConcurrentDictionary<Guid, DirectInvitationNotice> _lastInvitationNotices = new();
    private readonly ConcurrentDictionary<Guid, DirectInvitationNotice> _invitationChanges = new();

    private readonly Action<DirectMessageInbox, DirectInvitationNotice>? _invitationChanged;

    private void RestorePendingCalls(DirectInboxState state)
    {
        foreach (var call in state.PendingCalls ?? [])
        {
            if (call is not
                {
                    Kind: DirectOperationKind.MissedCall, AuthorId: var peerId,
                    MessageId: var id, OperationId: var operationId, Value.Length: 0
                } ||
                peerId == _profileId || id == Guid.Empty || operationId != id || call.CreatedUtc == default ||
                call.LogicalTime is <= 0 or >= long.MaxValue || call.ReplyToMessageId is not null ||
                call.ReadIds is not null) continue;
            _invitations.TryAdd(id, new TrackedInvitation(Environment.TickCount64, call));
        }
        if (_invitations.IsEmpty) return;

        _nextInvitationCheck = 0;
        _wakeups.Writer.TryWrite(true);
    }

    private Task RemovePendingCallAsync(Guid invitationId, CancellationToken token)
    {
        var pending = _state.PendingCalls;
        if (pending is null || pending.All(item => !(item.MessageId == invitationId))) return Task.CompletedTask;
        return SaveAsync(_state with
        {
            PendingCalls = [.. pending.Where(item => item.MessageId != invitationId)]
        }, token);
    }

    private async Task<DirectInvitationNotice> ReadInvitationNoticeAsync(Guid invitationId, CancellationToken token)
    {
        if (invitationId == Guid.Empty || _context is not { SessionToken: not null } context ||
            _hub is not { IsConnected: true } hub || !hub.UsesSessionToken(context.SessionToken))
            return new DirectInvitationNotice(invitationId, DirectInvitationState.Unavailable, Guid.Empty, null);
        try
        {
            var inboxId = InboxId;
            var notice = await hub.ReadInvitationAsync(new DirectInvitationRequest(inboxId,
                invitationId), token).ConfigureAwait(false);
            return notice.InvitationId == invitationId && inboxId == InboxId && ReferenceEquals(_hub, hub) &&
                   ReferenceEquals(_context, context) && hub.UsesSessionToken(context.SessionToken)
                ? notice : new DirectInvitationNotice(invitationId, DirectInvitationState.Unavailable, Guid.Empty, null);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            exception is InvalidOperationException or HubException or IOException or TimeoutException or
                System.Net.WebSockets.WebSocketException or OperationCanceledException)
        {
            return new DirectInvitationNotice(invitationId, DirectInvitationState.Unavailable, Guid.Empty, null);
        }
    }

    private bool TrackInvitation(Guid invitationId, DirectOperation? missedCall = null,
        DirectCallSignalArrival? incoming = null, PendingFileOffer? file = null)
    {
        if (invitationId == Guid.Empty || !_invitations.TryAdd(invitationId,
                new TrackedInvitation(Environment.TickCount64, missedCall, IsNew: true, Incoming: incoming, File: file))) return false;
        _nextInvitationCheck = 0;
        _wakeups.Writer.TryWrite(true);
        return true;
    }

    private void ForgetInvitation(Guid invitationId)
    {
        _invitations.TryRemove(invitationId, out _);
        _lastInvitationNotices.TryRemove(invitationId, out _);
        _invitationChanges.TryRemove(invitationId, out _);
    }

    internal async Task ReceiveInvitationChangesAsync(bool reconnected, CancellationToken token)
    {
        foreach (var id in _invitationChanges.Keys)
            if (_invitationChanges.TryRemove(id, out var notice))
                await ApplyDeferredDecisionAsync(notice, token).ConfigureAwait(false);

        var now = Environment.TickCount64;
        await ExpireUnavailableInvitationsAsync(now, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        if (_invitations.IsEmpty || !reconnected && now < _nextInvitationCheck) return;

        var candidates = _invitations.ToArray()
            .Where(item => item.Value.NextCheck == 0 || item.Value.NextCheck <= now ||
                           reconnected && (item.Value.Incoming is not null || item.Value.File is not null))
            .ToArray();
        var priority = candidates.Where(item => item.Value.IsNew)
            .OrderBy(item => item.Value.NextCheck)
            .ThenByDescending(item => item.Value.Started)
            .Take(NewInvitationReadPriority)
            .ToArray();
        var priorityIds = priority.Select(item => item.Key).ToHashSet();
        var due = priority.Concat(candidates.Where(item => !priorityIds.Contains(item.Key))
            .OrderBy(item => item.Value.NextCheck)
            .ThenBy(item => item.Value.Started)
            .Take(MaxInvitationReadsPerCycle - priority.Length)).ToArray();

        foreach (var (id, candidate) in due)
        {
            var preScheduled = candidate with { NextCheck = now + InvitationCheckInterval, IsNew = false };
            _invitations.TryUpdate(id, preScheduled, candidate);
            var decision = await ReadInvitationNoticeAsync(id, token).ConfigureAwait(false);
            if (decision.State != DirectInvitationState.Unavailable)
                await ApplyDeferredDecisionAsync(decision, token).ConfigureAwait(false);
            if (!_invitations.TryGetValue(id, out var current)) continue;

            var nextCheck = decision.State == DirectInvitationState.Unavailable
                ? now + InvitationUnavailableBackoffMilliseconds(current.UnavailableCount + 1)
                : now + InvitationCheckInterval;
            var updated = decision.State == DirectInvitationState.Unavailable
                ? current with
                {
                    NextCheck = nextCheck,
                    UnavailableSince = current.UnavailableSince == 0 ? now : current.UnavailableSince,
                    UnavailableCount = current.UnavailableCount + 1,
                    IsNew = false
                }
                : current with { NextCheck = nextCheck, UnavailableSince = 0, UnavailableCount = 0, IsNew = false };
            _invitations[id] = updated;
        }

        _nextInvitationCheck = _invitations.Values.Select(item =>
                item.NextCheck == 0 ? now + InvitationCheckInterval : item.NextCheck)
            .DefaultIfEmpty(long.MaxValue).Min();
    }

    internal static long InvitationUnavailableBackoffMilliseconds(int unavailableCount) =>
        Math.Min(60_000, InvitationCheckInterval * (1L << Math.Clamp(unavailableCount - 1, 0, 4)));

    internal async Task ExpireUnavailableInvitationsAsync(long now, DateTimeOffset utcNow,
        CancellationToken token)
    {
        foreach (var (id, pending) in _invitations)
        {
            var expiredPending = pending.MissedCall is { } call &&
                utcNow - call.CreatedUtc >= PendingCallLifetime;
            var accepted = _lastInvitationNotices.TryGetValue(id, out var notice) &&
                notice.State == DirectInvitationState.Accepted;
            var expiredEphemeral = pending.MissedCall is null &&
                ShouldExpireEphemeralInvitation(pending.UnavailableSince, now, accepted);
            if (!expiredPending && !expiredEphemeral && !(pending.File is not null && now - pending.Started >= PendingFileOfferLifetime)) continue;
            if (pending.MissedCall is not null)
                await RemovePendingCallAsync(id, token).ConfigureAwait(false);
            ForgetInvitation(id);
        }
    }

    internal static bool ShouldExpireEphemeralInvitation(long unavailableSince, long now,
        bool hasAcceptedDecision) =>
        !hasAcceptedDecision && unavailableSince != 0 &&
        now - unavailableSince >= EphemeralUnavailableLifetime;

    private async Task ApplyDeferredDecisionAsync(DirectInvitationNotice notice, CancellationToken token)
    {
        var id = notice.InvitationId;
        if (notice.State is DirectInvitationState.Ringing or DirectInvitationState.Expired &&
            _invitations.TryGetValue(id, out var pending) && (pending.Incoming is not null || pending.File is not null))
        {
            // A different device may have blocked the caller while the watcher was offline.
            // The invitation registry alone cannot confirm current contact or device permissions.
            if (_context is not { SessionToken: not null } context) return;
            var peerId = pending.Incoming?.Peer.Key.PeerId ?? pending.File!.Route.SenderUserId;
            bool allowed;
            try
            {
                await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
                allowed = pending.Incoming is not { } incoming || IsCurrentCallPeer(_state, incoming.Peer);
            }
            catch (AppApiException error) when (!token.IsCancellationRequested && error.StatusCode is 403 or 404)
            {
                allowed = false;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is AppApiException or HttpRequestException or DirectMessageActionException)
            {
                // Keep the pending invitation for the next polling cycle.
                return;
            }
            if (!ReferenceEquals(_context, context)) return;
            if (!allowed)
            {
                await RemovePendingCallAsync(id, token).ConfigureAwait(false);
                ForgetInvitation(id);
                return;
            }
            if (_invitationChanges.TryGetValue(id, out var newer) && newer != notice) return;
        }
        await ApplyDecisionAsync(notice, token).ConfigureAwait(false);
    }

    internal async Task ApplyDecisionAsync(DirectInvitationNotice notice, CancellationToken token)
    {
        var id = notice.InvitationId;
        if (!_invitations.TryGetValue(id, out var pending) ||
            notice.State == DirectInvitationState.Unavailable) return;
        if (_lastInvitationNotices.TryGetValue(id, out var previous) &&
            (previous == notice || previous.State == DirectInvitationState.Accepted &&
                notice.State is DirectInvitationState.Ringing or DirectInvitationState.Expired)) return;

        DirectCallSignalArrival? ring = null;
        switch (notice.State)
        {
            case DirectInvitationState.Ringing when pending.File is { } file:
                if (Environment.TickCount64 - pending.Started >= PendingFileOfferLifetime ||
                    !await ShowFileOfferAsync(file, token).ConfigureAwait(false))
                {
                    ForgetInvitation(id);
                    return;
                }
                break;
            case DirectInvitationState.Ringing when pending.Incoming is { } arrival &&
                IsCurrentCallPeer(_state, arrival.Peer) && _state.PendingCalls?.Any(call => call.MessageId == id) == true:
                {
                    var conversation = RequireConversation(arrival.Peer.Key.PeerId);
                    if (conversation.IsDeleted)
                        await SaveAsync(SetConversation(_state, conversation with { IsDeleted = false }), token)
                            .ConfigureAwait(false);
                    ring = arrival;
                    break;
                }
            case DirectInvitationState.Expired when pending.MissedCall is { } missed &&
                _state.Conversations.GetValueOrDefault(missed.AuthorId) is { Blocked: false } dialog:
                {
                    var next = DirectConversationHistory.Apply(dialog, missed, unread: false);
                    await SaveAsync(SetConversation(_state, next) with
                    {
                        PendingCalls = [.. (_state.PendingCalls ?? []).Where(item => item.MessageId != id)]
                    }, token).ConfigureAwait(false);
                    RequestHistorySync();
                    break;
                }
            case DirectInvitationState.Declined or DirectInvitationState.Expired or
                 DirectInvitationState.Ended or DirectInvitationState.Accepted:
                await RemovePendingCallAsync(id, token).ConfigureAwait(false);
                break;
        }
        if (pending.Incoming is not null || pending.File is not null)
            _invitations[id] = pending with { Incoming = null, File = null };
        _lastInvitationNotices[id] = notice;
        _invitationChanged?.Invoke(this, notice);
        if (ring is not null) _callSignal?.Invoke(ring);
        if (notice.State is DirectInvitationState.Declined or DirectInvitationState.Expired or
            DirectInvitationState.Ended || notice.State == DirectInvitationState.Accepted &&
            (pending.File is not null || pending.MissedCall is not null && notice.AcceptedInboxId != InboxId))
            ForgetInvitation(id);
    }

    // The control event and encrypted reply travel in separate queues. Bind the route before dispatching either.
    private async Task<bool> SelectRespondingDeviceAsync(DirectMessageSignalNotice signal, CancellationToken token)
    {
        var id = signal.InvitationId;
        if (!_invitations.ContainsKey(id)) return false;
        if (_lastInvitationNotices.TryGetValue(id, out var decision) && decision.State == DirectInvitationState.Accepted)
            return decision.AcceptedInboxId == signal.SenderInboxId;

        decision = await ReadInvitationNoticeAsync(id, token).ConfigureAwait(false);
        await ApplyDecisionAsync(decision, token).ConfigureAwait(false);
        return decision.State == DirectInvitationState.Accepted && decision.AcceptedInboxId == signal.SenderInboxId;
    }

    internal void OnInvitationChanged(DirectInvitationNotice notice)
    {
        if (!_invitations.ContainsKey(notice.InvitationId)) return;
        _invitationChanges[notice.InvitationId] = notice;
        _wakeups.Writer.TryWrite(true);
    }

    private DirectTarget RequirePinnedTarget(Guid peerId, Guid inboxId, long generation,
        DirectMessagePublicIdentity identity)
    {
        var state = _publishedState;
        if (_activationRequired || state.NeedsActivation || state.Conversations.GetValueOrDefault(peerId) is not
            { PendingIdentity: null, Blocked: false, PeerProfileKey: { } key } ||
            !_directories.TryGetValue(peerId, out var directory) || directory.IsBlocked ||
            directory.Devices.FirstOrDefault(candidate => candidate.InboxId == inboxId) is not { } device ||
            device.Generation != generation || device.Identity != identity || device.ProfilePublicKey != key)
            throw new DirectMessageActionException("Ключ или устройство собеседника изменились. Обновите диалог.");
        return new DirectTarget(peerId, directory.DisplayName, device);
    }

    private async Task<bool> RelayInvitationToOnlineDevicesAsync(ServerContext context, Guid peerId,
        Guid invitationId, DirectSignalAction action, string encoded, CancellationToken token)
    {
        var peer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
        if (peer.IsBlocked || peer.Devices.Count == 0) return false;
        var conversation = RequireConversation(peerId);
        if (conversation is not { PendingIdentity: null, Blocked: false, PeerProfileKey: { } key } ||
            peer.Devices.Any(device => device.ProfilePublicKey != key))
            throw new DirectMessageActionException("Ключ собеседника изменился. Сверьте эмодзи перед отправкой.");

        var available = peer.Devices.Where(device => device.IsOnline).ToArray();
        if (available.Length == 0) return false;
        return await RelayInvitationTargetsAsync(available, device =>
            TryInvitationTargetAsync(context, new DirectTarget(peerId, peer.DisplayName, device), invitationId,
                action, encoded, token), token).ConfigureAwait(false);
    }

    internal static async Task<bool> RelayInvitationTargetsAsync<T>(IEnumerable<T> targets,
        Func<T, Task<bool>> relay, CancellationToken token)
    {
        var sent = false;
        Exception? failure = null;
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await relay(target).ConfigureAwait(false)) sent = true;
            }
            catch (Exception error) when (!token.IsCancellationRequested && IsTransientSignalFailure(error))
            {
                // Each online device is independent. An unanswered relay must not destroy an
                // invitation already delivered to another device.
                failure ??= error;
            }
        }
        if (!sent && failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return sent;
    }

    private async Task<bool> EndInvitationAsync(ServerContext context, Guid peerId, Guid originalInboxId,
        Guid invitationId, string payload, CancellationToken token)
    {
        if (!_directories.TryGetValue(peerId, out var peer)) return false;
        // The first ringing recipient may have gone offline. Any remaining invitee can carry the owner's
        // cancellation, while the server accepts only the selected peer after an answer.
        foreach (var device in peer.Devices.OrderByDescending(item => item.InboxId == originalInboxId))
        {
            var target = RequirePinnedTarget(peerId, device.InboxId, device.Generation, device.Identity);
            if (await TryInvitationTargetAsync(context, target, invitationId, DirectSignalAction.End, payload,
                    token).ConfigureAwait(false)) return true;
        }
        return false;
    }

    private async Task<bool> TryInvitationTargetAsync(ServerContext context, DirectTarget target, Guid invitationId,
        DirectSignalAction action, string payload, CancellationToken token)
    {
        try
        {
            return await RelaySignalAsync(context, target, Guid.NewGuid(), invitationId, action, payload, token)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (!token.IsCancellationRequested && _hub is not { IsConnected: true })
        {
            return false;
        }
        catch (Exception exception) when (!token.IsCancellationRequested && IsStaleTarget(exception))
        {
            // This inbox was retired between discovery and the pre-key claim or relay. Other targets are independent.
            return false;
        }
    }

    internal static bool IsStaleTarget(Exception error) => error switch
    {
        AppApiException api => api.StatusCode == 409 || api.ServerCode == ApiErrorCodes.Conflict,
        HubException hub => SignalRCommandErrors.ToApplicationException(hub).ServerCode == ApiErrorCodes.Conflict,
        _ => false
    };

    private async Task<RelayDirectMessageSignalRequest> PrepareSignalAsync(ServerContext context, DirectTarget peer, Guid frameId,
        Guid invitationId, DirectSignalAction action, string encoded, CancellationToken token)
    {
        var (cipher, next) = await EncryptAsync(context, RequireConversation(peer.UserId), peer, frameId, null,
            encoded, token, invitationId, action).ConfigureAwait(false);
        await SaveAsync(SetConversation(_state, next), token).ConfigureAwait(false);
        return new RelayDirectMessageSignalRequest(_state.InboxId, peer.UserId,
            peer.Generation, frameId, cipher.SessionId, cipher.MessageType, cipher.Ciphertext, peer.InboxId,
            invitationId, action);
    }

    private async Task<bool> RelaySignalAsync(ServerContext context, DirectTarget peer, Guid frameId,
        Guid invitationId, DirectSignalAction action, string encoded, CancellationToken token)
    {
        if (_context is not { SessionToken: not null } current || !ReferenceEquals(current, context) ||
            _hub is not { IsConnected: true } hub || !hub.UsesSessionToken(context.SessionToken)) return false;
        var request = await PrepareSignalAsync(context, peer, frameId, invitationId, action, encoded, token)
            .ConfigureAwait(false);
        if (!ReferenceEquals(_hub, hub) || !ReferenceEquals(_context, context) ||
            !hub.UsesSessionToken(context.SessionToken)) return false;
        try
        {
            return await hub.RelayAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception error) when (action == DirectSignalAction.Accept && !token.IsCancellationRequested &&
            error is IOException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            // Retry the same encrypted frame only for the already chosen device. Never start WebRTC on uncertainty.
            var decision = await ReadInvitationNoticeAsync(invitationId, token).ConfigureAwait(false);
            if (decision.State != DirectInvitationState.Accepted || decision.AcceptedInboxId != InboxId) throw;
            return await hub.RelayAsync(request, token).ConfigureAwait(false);
        }
    }
}
