using System.Text.Json;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Transport.Realtime;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Relays live call events through the authenticated, encrypted inbox.</summary>
internal sealed partial class DirectMessageInbox
{
    internal enum CallLeaseStatus
    {
        Granted,
        PeerUnavailable,
        HubUnavailable,
        Denied
    }

    internal async Task<DirectMessagePeerDto> PrepareCallAsync(Guid peerId, CancellationToken token)
    {
        DirectMessagePeerDto? prepared = null;
        await ExclusiveAsync(async () =>
        {
            var context = RequireContext();
            await EnsureKeysAsync(context, token).ConfigureAwait(false);
            var peer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
            if (peer.IsBlocked || peer.Devices is not { Count: > 0 } devices ||
                !devices.Any(device => device.IsOnline))
                throw new DirectMessageActionException(_getText("DirectCallErrorPeerUnavailable"));
            var conversation = RequireConversation(peerId);
            if (conversation is not { PendingIdentity: null, PeerProfileKey: { } key } ||
                devices.Any(device => device.ProfilePublicKey != key))
                throw new DirectMessageActionException("Ключ собеседника изменился. Сверьте эмодзи перед звонком.");
            prepared = peer;
        }, token).ConfigureAwait(false);
        return prepared!;
    }

    internal async Task<DirectMessageCallIce> PrepareCallIceAsync(CancellationToken token)
    {
        var context = _context is { SessionToken: not null } current
            ? current
            : throw new IOException("Call signaling is offline.");
        var capabilities = await GetDirectMessageCapabilitiesAsync(context, token).ConfigureAwait(false);
        return await DirectMessageCallIce.CreateAsync(capabilities, token, context.ServerAddress).ConfigureAwait(false);
    }

    private bool IsCurrentCallPeer(DirectInboxState state, DirectCallPeer peer) =>
        !_activationRequired && !state.NeedsActivation && state.Generation == peer.LocalGeneration &&
        state.Conversations.GetValueOrDefault(peer.Key.PeerId) is
        { PendingIdentity: null, Blocked: false, PeerProfileKey: { } profileKey } &&
        _directories.TryGetValue(peer.Key.PeerId, out var directory) && !directory.IsBlocked &&
        directory.Devices.Any(device => device.InboxId == peer.PeerInboxId &&
                                        device.Generation == peer.Generation &&
                                        device.Identity == peer.Identity &&
                                        device.ProfilePublicKey == profileKey);

    internal async Task<CallLeaseStatus> RenewCallLeaseAsync(DirectCallPeer peer, CancellationToken token)
    {
        ServerContext? context;
        ServerContext? detachedContext;
        lock (_contextGate)
        {
            context = _context;
            detachedContext = _transientlyDetachedContext;
        }

        var state = _publishedState;
        if (!IsCurrentCallPeer(state, peer)) return CallLeaseStatus.Denied;

        if (context is null)
        {
            return detachedContext is
            {
                Session: not null, State: ServerContextState.Failed or ServerContextState.Connected
            }
                ? CallLeaseStatus.HubUnavailable
                : CallLeaseStatus.Denied;
        }

        if (context.State != ServerContextState.Connected ||
            context.SessionToken is null)
            return context is { State: ServerContextState.Failed, Session: not null }
                ? CallLeaseStatus.HubUnavailable
                : CallLeaseStatus.Denied;

        if (_hub is not { IsConnected: true } hub) return CallLeaseStatus.HubUnavailable;
        if (!hub.UsesSessionToken(context.SessionToken))
        {
            Wake();
            return CallLeaseStatus.HubUnavailable;
        }

        try
        {
            var granted = await hub.RenewPeerLeaseAsync(new DirectMessagePeerLeaseRequest(state.InboxId,
                peer.Key.PeerId, peer.Generation, peer.PeerInboxId, peer.Id), token)
                .ConfigureAwait(false);
            if (!ReferenceEquals(context, _context) || !ReferenceEquals(hub, _hub) ||
                !hub.UsesSessionToken(context.SessionToken))
                return CallLeaseStatus.HubUnavailable;
            return granted ? CallLeaseStatus.Granted : CallLeaseStatus.PeerUnavailable;
        }
        catch (Microsoft.AspNetCore.SignalR.HubException exception)
        {
            if (!ReferenceEquals(context, _context) || !ReferenceEquals(hub, _hub) ||
                !hub.UsesSessionToken(context.SessionToken))
                return CallLeaseStatus.HubUnavailable;

            var error = SignalRCommandErrors.ToApplicationException(exception);
            return error.IsRateLimited
                ? CallLeaseStatus.HubUnavailable
                : CallLeaseStatus.Denied;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or
                                              System.Net.WebSockets.WebSocketException or TimeoutException ||
                                          exception is OperationCanceledException &&
                                          !_lifetime.IsCancellationRequested ||
                                          exception is InvalidOperationException &&
                                          (!ReferenceEquals(_hub, hub) || !hub.IsConnected))
        {
            return CallLeaseStatus.HubUnavailable;
        }
    }

    internal ServerContextKey CallServer => new(_instanceId, RequireContext().ServerAddress);
    internal long CallInboxGeneration => _publishedState.Generation;

    internal bool TrySelectCallPeer(Guid peerId, Guid peerInboxId, Guid callId, long localGeneration,
        out DirectCallPeer selected)
    {
        selected = null!;
        if (_publishedState.Generation != localGeneration ||
            !_directories.TryGetValue(peerId, out var directory) ||
            directory.Devices.FirstOrDefault(candidate => candidate.InboxId == peerInboxId) is not { } device ||
            _publishedState.Conversations.GetValueOrDefault(peerId) is not
            { PendingIdentity: null, Blocked: false, PeerProfileKey: { } key } ||
            device.ProfilePublicKey != key) return false;
        selected = new DirectCallPeer(Key(peerId), directory.DisplayName, callId, device.Generation,
            localGeneration, device.InboxId, device.Identity);
        return true;
    }

    internal async Task SendCallSignalAsync(DirectCallPeer peer, DirectCallSignal signal, CancellationToken token)
    {
        RelayDirectMessageSignalRequest? acceptance = null;
        await ExclusiveAsync(async () =>
        {
            var allowReconnect = signal.Kind is DirectCallSignalKind.RestartNeeded or DirectCallSignalKind.RestartOffer
                or DirectCallSignalKind.RestartAnswer or DirectCallSignalKind.IceCandidates or DirectCallSignalKind.IceComplete;
            if (allowReconnect && _context is not { SessionToken: not null })
                throw new IOException("Call signaling is offline.");
            var context = RequireContext();
            if (_state.Generation != peer.LocalGeneration)
                throw new DirectMessageActionException(_getText("DirectCallErrorInboxChanged"));
            if (signal.Kind == DirectCallSignalKind.Invite)
                signal = signal with
                {
                    InvitedUtc = DateTimeOffset.UtcNow,
                    LogicalTime = NextLogicalTime(RequireConversation(peer.Key.PeerId))
                };
            var payload = DirectCallSignal.Prefix +
                          JsonSerializer.Serialize(signal, DirectMessageJsonContext.Default.DirectCallSignal);
            var hub = _hub;
            try
            {
                var action = signal.Kind switch
                {
                    DirectCallSignalKind.Invite => DirectSignalAction.InviteCall,
                    DirectCallSignalKind.Accept => DirectSignalAction.Accept,
                    DirectCallSignalKind.Decline => DirectSignalAction.Decline,
                    DirectCallSignalKind.End => DirectSignalAction.End,
                    _ => DirectSignalAction.Signal
                };
                var frameId = Guid.NewGuid();
                if (action == DirectSignalAction.Accept)
                {
                    var target = RequirePinnedTarget(peer.Key.PeerId, peer.PeerInboxId, peer.Generation, peer.Identity);
                    acceptance = await PrepareSignalAsync(context, target, frameId, peer.Id, action, payload, token)
                        .ConfigureAwait(false);
                    return;
                }
                var sent = action switch
                {
                    DirectSignalAction.InviteCall => await RelayInvitationToOnlineDevicesAsync(context, peer.Key.PeerId,
                        peer.Id, action, payload, token).ConfigureAwait(false),
                    DirectSignalAction.End => await EndInvitationAsync(context, peer.Key.PeerId, peer.PeerInboxId,
                        peer.Id, payload, token).ConfigureAwait(false),
                    _ => await RelaySignalAsync(context,
                        RequirePinnedTarget(peer.Key.PeerId, peer.PeerInboxId, peer.Generation, peer.Identity),
                        frameId, peer.Id, action, payload, token).ConfigureAwait(false)
                };
                if (sent)
                {
                    switch (action)
                    {
                        case DirectSignalAction.InviteCall:
                            TrackInvitation(peer.Id);
                            break;
                        case DirectSignalAction.Decline or DirectSignalAction.End:
                            ForgetInvitation(peer.Id);
                            break;
                    }
                    return;
                }
            }
            catch (InvalidOperationException error) when (allowReconnect &&
                                                          (!ReferenceEquals(hub, _hub) || hub is not
                                                          { IsConnected: true }))
            {
                throw new IOException("Call signaling is reconnecting.", error);
            }
            catch (Microsoft.AspNetCore.SignalR.HubException error) when (allowReconnect &&
                                                                          SignalRCommandErrors
                                                                                  .ToApplicationException(error)
                                                                                  .ServerCode is ApiErrorCodes
                                                                                  .SessionExpired
                                                                              or ApiErrorCodes.RateLimited)
            {
                throw new IOException("Call signaling is temporarily unavailable.", error);
            }

            if (allowReconnect) throw new IOException("The peer is reconnecting.");
            throw new DirectMessageActionException(_getText("DirectCallErrorPeerUnavailable"));
        }, token).ConfigureAwait(false);

        // Keep the encrypted frame, but release the inbox gate so the watcher can reconnect between attempts.
        if (acceptance is not null &&
            !await RelayCallAcceptanceAsync(acceptance, RelayAsync, ReadInvitationNoticeAsync, token).ConfigureAwait(false))
            throw new DirectMessageActionException(_getText("DirectCallErrorPeerUnavailable"));

        return;

        async Task<bool> RelayAsync(RelayDirectMessageSignalRequest request, CancellationToken ct)
        {
            var state = _publishedState;
            if (state.InboxId != request.InboxId || !IsCurrentCallPeer(state, peer))
                throw new DirectMessageActionException(_getText("DirectCallErrorInboxChanged"));
            if (_context is not { SessionToken: { } access } || _hub is not { IsConnected: true } online ||
                !online.UsesSessionToken(access)) return false;
            try
            {
                return await online.RelayAsync(request, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (!ReferenceEquals(online, _hub) || !online.IsConnected)
            {
                return false;
            }
            catch (Microsoft.AspNetCore.SignalR.HubException error) when (
                SignalRCommandErrors.ToApplicationException(error).ServerCode is ApiErrorCodes.SessionExpired
                    or ApiErrorCodes.RateLimited)
            {
                return false;
            }
        }
    }

    internal static async Task<bool> RelayCallAcceptanceAsync(RelayDirectMessageSignalRequest request,
        Func<RelayDirectMessageSignalRequest, CancellationToken, Task<bool>> relay,
        Func<Guid, CancellationToken, Task<DirectInvitationNotice>> readDecision, CancellationToken token)
    {
        // The connection deadline bounds retries. The server may have committed Accept before returning false.
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 0)
            {
                if (attempt > 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                var decision = await readDecision(request.InvitationId, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (decision.State == DirectInvitationState.Unavailable) continue;
                if (decision.InvitationId != request.InvitationId ||
                    decision.State != DirectInvitationState.Ringing &&
                    !(decision.State == DirectInvitationState.Accepted && decision.AcceptedInboxId == request.InboxId))
                    return false;
            }
            try
            {
                if (await relay(request, token).ConfigureAwait(false)) return true;
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or TimeoutException or
                System.Net.WebSockets.WebSocketException or OperationCanceledException)
            {
                // The decision lookup distinguishes a lost response from an uncommitted answer.
            }
        }
    }

    internal async Task ReceiveCallSignalAsync(DirectMessageSignalNotice notice, DirectConversation conversation,
        string? accountState, string serialized, CancellationToken token)
    {
        DirectCallSignal? signal;
        try
        {
            signal = JsonSerializer.Deserialize(serialized.AsSpan(DirectCallSignal.Prefix.Length),
                DirectMessageJsonContext.Default.DirectCallSignal);
        }
        catch (JsonException)
        {
            return;
        }

        if (signal is null || !signal.IsValid || notice.InvitationId != signal.CallId ||
            _activationRequired || _state.NeedsActivation || conversation.Blocked ||
            conversation.PeerProfileKey is not { } profileKey ||
            !_directories.TryGetValue(notice.SenderUserId, out var directory) ||
            !directory.Devices.Any(device => device.InboxId == notice.SenderInboxId &&
                                             device.Identity == notice.SenderIdentity &&
                                             device.ProfilePublicKey == profileKey)) return;
        if (notice.Action != signal.Kind switch
        {
            DirectCallSignalKind.Invite => DirectSignalAction.InviteCall,
            DirectCallSignalKind.Accept => DirectSignalAction.Accept,
            DirectCallSignalKind.Decline => DirectSignalAction.Decline,
            DirectCallSignalKind.End => DirectSignalAction.End,
            _ => DirectSignalAction.Signal
        }) return;
        var peer = new DirectCallPeer(Key(notice.SenderUserId), conversation.DisplayName, signal.CallId,
            notice.SenderGeneration, notice.RecipientGeneration, notice.SenderInboxId, notice.SenderIdentity);
        var arrival = new DirectCallSignalArrival(peer, signal);
        var next = WithDecodedAccount(SetConversation(_state, conversation), accountState);
        if (notice.Action == DirectSignalAction.InviteCall)
        {
            if (signal.InvitedUtc is not { } created || created == default ||
                signal.LogicalTime is <= 0 or >= long.MaxValue || _invitations.ContainsKey(signal.CallId)) return;
            // The relay cannot replay this frame. Persist only the pending history entry and keep the live route in memory.
            var pending = new DirectOperation(signal.CallId, DirectOperationKind.MissedCall, signal.CallId,
                notice.SenderUserId, "", created, LogicalTime: signal.LogicalTime);
            await SaveAsync(next with
            {
                PendingCalls = [.. next.PendingCalls ?? [], pending]
            }, token).ConfigureAwait(false);
            if (!TrackInvitation(signal.CallId, pending, arrival)) return;
            var decision = await ReadInvitationNoticeAsync(signal.CallId, token).ConfigureAwait(false);
            await ApplyDecisionAsync(decision, token).ConfigureAwait(false);
            return;
        }
        await SaveAsync(next, token).ConfigureAwait(false);
        if (notice.Action == DirectSignalAction.Accept &&
            !await SelectRespondingDeviceAsync(notice, token).ConfigureAwait(false)) return;
        _callSignal?.Invoke(arrival);
    }
}
