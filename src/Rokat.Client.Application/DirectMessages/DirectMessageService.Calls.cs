using System.Threading.Channels;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Media;
using Rokat.Media.Pion;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Coordinates one live personal call across all connected inboxes and the shared media session.</summary>
public sealed partial class DirectMessageService
{
    // The server expires ringing invitations after 35 seconds. Local cleanup must not preempt that decision.
    private static readonly TimeSpan CallRingTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CallConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IceCandidateBatchDelay = TimeSpan.FromMilliseconds(20);
    private readonly Lock _callGate = new();
    private ActiveDirectCall? _activeCall;
    private (DirectMessageInbox Inbox, DirectCallPeer Peer, Guid Id)? _pendingIncomingCall;
    private Func<CancellationToken, Task<GlobalMediaCoordinator>>? _getCallMedia;
    private string? _callError;

    public event Action? CallChanged;

    public void ConfigureCalls(Func<CancellationToken, Task<GlobalMediaCoordinator>> getMedia) =>
        _getCallMedia = getMedia;

    public DirectCallOverview? Call
    {
        get
        {
            lock (_callGate) return _activeCall?.Overview;
        }
    }

    public string? CallError
    {
        get
        {
            lock (_callGate) return _callError;
        }
    }

    public async Task StartCallAsync(DirectConversationKey key, CancellationToken token)
    {
        var inbox = RequireInbox(key);
        if (_getCallMedia is null)
            throw new DirectMessageActionException(_getText("DirectCallErrorUnavailable"));
        var peer = await inbox.PrepareCallAsync(key.PeerId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var targetDevice = peer.Devices.First(device => device.IsOnline);
        var id = Guid.NewGuid();
        var target = new DirectCallPeer(key, peer.DisplayName, id, targetDevice.Generation,
            inbox.CallInboxGeneration, targetDevice.InboxId, targetDevice.Identity);
        if (!TryStartCall(inbox, target, id, incoming: false))
            throw new DirectMessageActionException(_getText("DirectCallErrorAlreadyInCall"));
    }

    public async Task AcceptCallAsync(Guid callId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ActiveDirectCall pending;
        var changed = false;
        lock (_callGate)
        {
            if (_activeCall is not { Incoming: true } call || call.Id != callId ||
                call.Cancel.IsCancellationRequested)
                throw new DirectMessageActionException(_getText("DirectCallErrorNoAnswer"));
            pending = call;
            if (call.Overview.State == DirectCallState.Incoming)
            {
                call.Overview = call.Overview with { State = DirectCallState.Connecting };
                call.Accepted.TrySetResult();
                changed = true;
            }
        }

        if (changed) CallChanged?.Invoke();
        if (!await pending.AnswerConfirmed.Task.WaitAsync(token).ConfigureAwait(false))
            throw new DirectMessageActionException(_getText("DirectCallErrorNoAnswer"));
    }

    public Task EndCallAsync(Guid callId, CancellationToken token) =>
        EndCallAsync(callId, incomingOnly: false, token);

    public Task DeclineCallAsync(Guid callId, CancellationToken token) =>
        EndCallAsync(callId, incomingOnly: true, token);

    /// <summary>Stops ringing on this device while leaving the shared invitation available to other devices.</summary>
    public async Task SilenceIncomingCallHereAsync(Guid callId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task? completion = null;
        lock (_callGate)
        {
            if (_activeCall is { Overview.State: DirectCallState.Incoming } call && call.Id == callId &&
                !call.Cancel.IsCancellationRequested)
            {
                call.Terminal = null;
                call.Overview = call.Overview with { State = DirectCallState.Ending };
                call.Cancel.Cancel();
                completion = call.Completion;
            }
        }
        CallChanged?.Invoke();
        if (completion is not null) await completion.ConfigureAwait(false);
    }

    private Task EndCallForRoomAsync(Guid callId, CancellationToken token) =>
        EndCallAsync(callId, incomingOnly: false, token, waitForMediaOnly: true);

    private async Task EndCallAsync(Guid callId, bool incomingOnly, CancellationToken token,
        bool waitForMediaOnly = false)
    {
        token.ThrowIfCancellationRequested();
        Task? completion = null;
        var changed = false;
        lock (_callGate)
        {
            if (_activeCall is { } call && call.Id == callId &&
                (!incomingOnly || call.Overview.State == DirectCallState.Incoming))
            {
                token.ThrowIfCancellationRequested();
                if (!incomingOnly) _pendingIncomingCall = null;
                if (!call.Cancel.IsCancellationRequested)
                {
                    call.Terminal = call.Overview.State == DirectCallState.Incoming
                        ? DirectCallSignalKind.Decline
                        : DirectCallSignalKind.End;
                    call.Overview = call.Overview with { State = DirectCallState.Ending };
                    call.Cancel.Cancel();
                    changed = true;
                }

                completion = waitForMediaOnly ? call.MediaReleased.Task : call.Completion;
            }
        }

        if (changed) CallChanged?.Invoke();
        if (completion is not null) await completion.ConfigureAwait(false);
    }

    private bool TryStartCall(DirectMessageInbox inbox, DirectCallPeer peer, Guid id, bool incoming)
    {
        lock (_callGate)
        {
            if (_activeCall is not null || _getCallMedia is null || _lifetime.IsCancellationRequested) return false;
            var call = new ActiveDirectCall(inbox, peer, id, incoming, _lifetime.Token);
            _callError = null;
            _activeCall = call;
            call.Completion = Task.Run(() => RunCallAsync(call));
        }

        CallChanged?.Invoke();
        return true;
    }

    internal void ReceiveCallSignal(DirectCallSignalArrival arrival)
    {
        var (peer, signal) = arrival;
        if (signal.Kind == DirectCallSignalKind.Invite)
        {
            var inbox = RequireInbox(peer.Key);
            lock (_callGate)
            {
                if (_activeCall is { Incoming: false, Overview.State: DirectCallState.Calling } outgoing &&
                    !outgoing.Cancel.IsCancellationRequested && !outgoing.Accepted.Task.IsCompleted &&
                    !outgoing.InvitationAccepted)
                {
                    // Both peers keep the same invitation. The yielding device rings normally after cleanup.
                    if (DirectCallCollisionPolicy.ShouldYield(outgoing.Peer, signal.CallId, peer))
                    {
                        _pendingIncomingCall = (inbox, peer, signal.CallId);
                        outgoing.Overview = outgoing.Overview with { State = DirectCallState.Ending };
                        outgoing.Cancel.Cancel();
                    }

                    return;
                }
            }

            // A busy or silenced device stays local; other authorized devices may still answer.
            _ = TryStartCall(inbox, peer, signal.CallId, incoming: true);
            return;
        }

        lock (_callGate)
        {
            if (_pendingIncomingCall is { } pending && pending.Id == signal.CallId &&
                DirectCallCollisionPolicy.MatchesRoute(pending.Peer, peer) &&
                signal.Kind is DirectCallSignalKind.End or DirectCallSignalKind.Decline or DirectCallSignalKind.Busy)
                _pendingIncomingCall = null;
            if (_activeCall is not { } call || call.Id != signal.CallId ||
                !DirectCallCollisionPolicy.MatchesRoute(call.Peer, peer) ||
                call.Cancel.IsCancellationRequested) return;
            switch (signal.Kind)
            {
                case DirectCallSignalKind.Accept when !call.Incoming:
                    call.Accepted.TrySetResult();
                    break;
                case DirectCallSignalKind.Decline:
                case DirectCallSignalKind.Busy:
                case DirectCallSignalKind.End:
                    call.Terminal = null;
                    call.RemoteError = signal.Kind switch
                    {
                        DirectCallSignalKind.Decline => _getText("DirectCallErrorDeclined"),
                        DirectCallSignalKind.Busy => _getText("DirectCallErrorBusy"),
                        _ => null
                    };
                    call.Cancel.Cancel();
                    break;
                case DirectCallSignalKind.Offer when call is { Incoming: true, Accepted.Task.IsCompletedSuccessfully: true }:
                case DirectCallSignalKind.Answer when call is { Incoming: false, Accepted.Task.IsCompletedSuccessfully: true }:
                    if (!call.Descriptions.Writer.TryWrite(signal)) call.Cancel.Cancel();
                    break;
                case DirectCallSignalKind.IceCandidates when call.Accepted.Task.IsCompletedSuccessfully:
                case DirectCallSignalKind.IceComplete when call.Accepted.Task.IsCompletedSuccessfully:
                    if (Volatile.Read(ref call.IceRestartStarted) != 0 || call.RemoteIceComplete) break;
                    var generation = call.RemoteIceGeneration.Task;
                    if (!call.IceCandidates.TryWrite(signal,
                            generation.IsCompletedSuccessfully ? generation.Result : null))
                        call.Cancel.Cancel();
                    break;
                case DirectCallSignalKind.RestartOffer when call is { Incoming: true, Accepted.Task.IsCompletedSuccessfully: true }:
                case DirectCallSignalKind.RestartAnswer or DirectCallSignalKind.RestartNeeded
                    when call is { Incoming: false, Accepted.Task.IsCompletedSuccessfully: true }:
                    Volatile.Write(ref call.IceRestartStarted, 1);
                    call.RecoveryEvents.TryWrite(signal);
                    break;
            }
        }
    }

    private void ReceiveInvitationChanged(DirectMessageInbox inbox, DirectInvitationNotice notice)
    {
        inbox.ApplyFileInvitationChanged(notice);
        lock (_callGate)
        {
            if (_pendingIncomingCall is { } pending && ReferenceEquals(pending.Inbox, inbox) &&
                pending.Id == notice.InvitationId &&
                DirectInvitationDevicePolicy.Decide(notice.State, incoming: true, inbox.InboxId,
                    notice.AcceptedInboxId) != DirectInvitationDeviceAction.Keep)
                _pendingIncomingCall = null;
            if (_activeCall is not { } call || !ReferenceEquals(call.Inbox, inbox) ||
                call.Id != notice.InvitationId || call.Cancel.IsCancellationRequested) return;
            if (!call.Incoming && notice.State == DirectInvitationState.Accepted)
                call.InvitationAccepted = true;
            var decision = DirectInvitationDevicePolicy.Decide(notice.State, call.Incoming, inbox.InboxId,
                notice.AcceptedInboxId);
            if (decision is DirectInvitationDeviceAction.Stop or DirectInvitationDeviceAction.SilenceLocally)
            {
                call.Terminal = null;
                var errorKey = (call.Incoming, notice.State) switch
                {
                    (false, DirectInvitationState.Declined) => "DirectCallErrorDeclined",
                    (false, DirectInvitationState.Expired) => "DirectCallErrorNoAnswer",
                    _ => null
                };
                if (errorKey is not null) call.RemoteError = _getText(errorKey);
                call.Cancel.Cancel();
            }
            else if (notice.State == DirectInvitationState.Accepted &&
                     notice.AcceptedInboxId != Guid.Empty && !call.Incoming &&
                     inbox.TrySelectCallPeer(call.Peer.Key.PeerId, notice.AcceptedInboxId, call.Peer.Id,
                         call.Peer.LocalGeneration, out var selected))
            {
                call.Peer = selected;
            }
        }
        CallChanged?.Invoke();
    }

    private async Task RunCallAsync(ActiveDirectCall call)
    {
        var token = call.Cancel.Token;
        GlobalMediaCoordinator? media = null;
        string? error = null;
        Task? lease = null;
        Task? localIceSender = null;
        Task? remoteIceReceiver = null;
        try
        {
            using (var ring = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                ring.CancelAfter(CallRingTimeout);
                if (!call.Incoming)
                    await SendAndTakeMediaAsync(DirectCallSignalKind.Invite, ring.Token).ConfigureAwait(false);
                try
                {
                    await call.Accepted.Task.WaitAsync(ring.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    lock (_callGate) call.Terminal = null;
                    throw new DirectMessageActionException(_getText("DirectCallErrorNoAnswer"));
                }
            }

            UpdateCallState(call, DirectCallState.Connecting);
            PionMediaSession? pion = null;
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(CallConnectTimeout);
                if (call.Incoming)
                {
                    await SendAndTakeMediaAsync(DirectCallSignalKind.Accept, connect.Token).ConfigureAwait(false);
                    call.AnswerConfirmed.TrySetResult(true);
                }
                var callMedia = media!;
                lease = MaintainCallAccessAsync(call);
                await call.LeaseGranted.Task.WaitAsync(connect.Token).ConfigureAwait(false);
                var ice = await call.Inbox.PrepareCallIceAsync(connect.Token).ConfigureAwait(false);
                localIceSender = SendLocalIceCandidatesAsync(call, ice, token);
                remoteIceReceiver = ReceiveRemoteIceCandidatesAsync(call, ice, token);
                string? offer = null;
                if (call.Incoming)
                {
                    offer = FilterCallDescription(ice,
                        await ReadDescriptionAsync(call, connect.Token).ConfigureAwait(false),
                        local: false);
                    call.RemoteIceGeneration.TrySetResult(DirectMessageCallIce.GetIceUsernameFragment(offer));
                }

                async Task<string?> ExchangeDescription(string description, CancellationToken cancellation)
                {
                    var kind = call.Incoming ? DirectCallSignalKind.Answer : DirectCallSignalKind.Offer;
                    await SendDescriptionAsync(call, kind, 0, FilterCallDescription(ice, description, local: true),
                            cancellation)
                        .ConfigureAwait(false);
                    if (call.Incoming) return null;
                    var remote = FilterCallDescription(ice,
                        await ReadDescriptionAsync(call, cancellation).ConfigureAwait(false), local: false);
                    call.RemoteIceGeneration.TrySetResult(DirectMessageCallIce.GetIceUsernameFragment(remote));
                    return remote;
                }

                var direct = new PionDirectCall(call.Peer.Key.PeerId, offer, ice.Servers, ExchangeDescription,
                    candidate =>
                    {
                        if (Volatile.Read(ref call.IceRestartStarted) == 0 &&
                            !call.LocalIceCandidates.Writer.TryWrite(candidate)) call.Cancel.Cancel();
                    }, sink => call.CandidateSink.TrySetResult(sink), relay => UpdateCallRoute(call, relay), ice.LanServerHost);
                await callMedia.ConnectDirectCallAsync(call.Inbox.CallServer,
                    call.Id, call.Peer.Name,
                    (session, cancellation) =>
                    {
                        pion = (PionMediaSession)session;
                        return ConnectDirectWithFreshLeaseAsync(call, callMedia, pion, direct, cancellation);
                    },
                    connect.Token).ConfigureAwait(false);
                connect.Token.ThrowIfCancellationRequested();
            }

            UpdateCallState(call, DirectCallState.Connected);
            await MaintainCallRecoveryAsync(call, pion!, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_callGate) error = call.RemoteError;
        }
        catch (DirectMessageActionException exception)
        {
            error = exception.Message;
        }
        catch (Exception exception)
        {
            error = _getText("DirectCallErrorConnect");
            _logger.WriteSafeFailure(exception, "DirectCall.Connect", instanceId: call.Peer.Key.InstanceId);
        }
        finally
        {
            call.AnswerConfirmed.TrySetResult(false);
            DirectCallSignalKind? terminal;
            bool changed;
            lock (_callGate)
            {
                changed = call.Overview.State != DirectCallState.Ending;
                if (changed) call.Overview = call.Overview with { State = DirectCallState.Ending };
                call.Cancel.Cancel();
                terminal = call.Terminal;
            }

            if (changed) CallChanged?.Invoke();
            var closePeer = terminal is { } kind
                ? SendTerminalAsync(call.Inbox, call.Peer, call.Id, kind)
                : Task.CompletedTask;
            try
            {
                if (media is not null) await media.EndDirectCallAsync(call.Id).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.WriteSafeFailure(exception, "DirectCall.Cleanup", instanceId: call.Peer.Key.InstanceId);
            }
            finally
            {
                // The negotiated room can take over capture while the final signal is still in flight.
                call.MediaReleased.TrySetResult();
                if (localIceSender is not null) await localIceSender.ConfigureAwait(false);
                if (remoteIceReceiver is not null) await remoteIceReceiver.ConfigureAwait(false);
                if (lease is not null) await lease.ConfigureAwait(false);
                await closePeer.ConfigureAwait(false);
                FinishCall(call, error);
            }

            CallChanged?.Invoke();
        }

        // Do not disturb the room for a failed invitation, or an answer won by another device.
        async Task SendAndTakeMediaAsync(DirectCallSignalKind kind, CancellationToken ct)
        {
            await call.Inbox.SendCallSignalAsync(call.Peer, new DirectCallSignal(call.Id, kind), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            media = await _getCallMedia!(ct).ConfigureAwait(false);
            await media.ReserveDirectCallAsync(call.Id, EndCallForRoomAsync, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    private void FinishCall(ActiveDirectCall call, string? error)
    {
        lock (_callGate)
        {
            _activeCall = null;
            _callError = _lifetime.IsCancellationRequested ? null : error;
            call.Cancel.Dispose();
            if (_pendingIncomingCall is { } pending && !_lifetime.IsCancellationRequested)
            {
                _pendingIncomingCall = null;
                var incoming = new ActiveDirectCall(pending.Inbox, pending.Peer, pending.Id, true, _lifetime.Token);
                _activeCall = incoming;
                _callError = null;
                incoming.Completion = Task.Run(() => RunCallAsync(incoming));
            }
        }
    }

    private void UpdateCallState(ActiveDirectCall call, DirectCallState state)
    {
        lock (_callGate)
        {
            if (!ReferenceEquals(_activeCall, call) || call.Cancel.IsCancellationRequested ||
                call.Overview.State == state)
                return;
            call.Overview = call.Overview with { State = state };
        }

        CallChanged?.Invoke();
    }

    private void UpdateCallRoute(ActiveDirectCall call, bool? relayed)
    {
        var route = relayed switch
        {
            true => DirectCallRoute.Relay,
            false => DirectCallRoute.Direct,
            _ => DirectCallRoute.Unknown
        };
        lock (_callGate)
        {
            if (!ReferenceEquals(_activeCall, call) || call.Cancel.IsCancellationRequested ||
                call.Overview.Route == route)
                return;
            call.Overview = call.Overview with { Route = route };
            if (route == DirectCallRoute.Unknown) call.RecoveryEvents.ReportRouteLoss();
        }

        CallChanged?.Invoke();
    }

    private async Task MaintainCallAccessAsync(ActiveDirectCall call)
    {
        var token = call.Cancel.Token;
        var lastRenewed = Environment.TickCount64;
        var mediaPaused = false;
        try
        {
            while (true)
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(2));
                var status = await call.Inbox.RenewCallLeaseAsync(call.Peer, request.Token).ConfigureAwait(false);
                var elapsed = Environment.TickCount64 - lastRenewed;
                GlobalMediaCoordinator? media;
                lock (_callGate) media = call.Media;
                if (media is not null && !media.HasDirectCallConnection(call.Id))
                    throw new DirectMessageActionException(_getText("DirectCallErrorMediaLost"));
                var action = DirectCallLeasePolicy.Decide(status, media is not null, elapsed);
                if (action == DirectCallLeaseAction.End)
                {
                    ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery,
                        "DirectCallLease", $"End{status}", durationMilliseconds: elapsed);
                    throw new DirectMessageActionException(_getText("DirectCallErrorPeerLost"));
                }

                if (status == DirectMessageInbox.CallLeaseStatus.Granted)
                {
                    lastRenewed = Environment.TickCount64;
                    call.LeaseGranted.TrySetResult();
                }

                if (media is not null && action != DirectCallLeaseAction.Wait)
                {
                    var pause = action == DirectCallLeaseAction.Pause;
                    if (mediaPaused != pause)
                    {
                        await media.RunDirectCallCommandAsync(call.Id,
                                (session, ct) => ((PionMediaSession)session).SetDirectMediaPausedAsync(pause, ct),
                                token)
                            .ConfigureAwait(false);
                        mediaPaused = pause;
                        ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery,
                            "DirectCallLease", pause ? $"Pause{status}" : "Resumed", durationMilliseconds: elapsed);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            lock (_callGate)
            {
                if (token.IsCancellationRequested) return;
                call.RemoteError = exception is DirectMessageActionException
                    ? exception.Message
                    : _getText("DirectCallErrorPeerLost");
                call.Cancel.Cancel();
            }
        }
    }

    private async Task ConnectDirectWithFreshLeaseAsync(ActiveDirectCall call, GlobalMediaCoordinator media,
        PionMediaSession session, PionDirectCall direct, CancellationToken token)
    {
        await session.ConnectDirectAsync(direct, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (await call.Inbox.RenewCallLeaseAsync(call.Peer, token).ConfigureAwait(false) !=
            DirectMessageInbox.CallLeaseStatus.Granted)
            throw new DirectMessageActionException(_getText("DirectCallErrorPeerLost"));
        lock (_callGate) call.Media = media;
    }


    private async Task SendTerminalAsync(DirectMessageInbox inbox, DirectCallPeer peer, Guid id,
        DirectCallSignalKind kind)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await inbox.SendCallSignalAsync(peer, new DirectCallSignal(id, kind), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "DirectCall.End", instanceId: peer.Key.InstanceId);
        }
    }

    private string FilterCallDescription(DirectMessageCallIce ice, string description, bool local)
    {
        var filtered = ice.FilterDescription(description, out var host, out var allowedHost);
        _logger.Information(SafeClientLog.DirectCallIceTemplate, local, host, allowedHost);
        return filtered;
    }

    private async Task SendDescriptionAsync(ActiveDirectCall call, DirectCallSignalKind kind, int restartRound,
        string description, CancellationToken token)
    {
        const int size = DirectCallSignal.FragmentSize;
        var count = (description.Length + size - 1) / size;
        if (count is < 1 or > DirectCallSignal.MaximumFragments)
            throw new DirectMessageActionException(_getText("DirectCallErrorDescription"));
        for (var part = 0; part < count; part++)
        {
            var fragment = description.Substring(part * size, Math.Min(size, description.Length - part * size));
            await call.Inbox
                .SendCallSignalAsync(call.Peer, new DirectCallSignal(call.Id, kind, fragment, part, count, restartRound), token)
                .ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadDescriptionAsync(ActiveDirectCall call, CancellationToken token)
    {
        var reader = call.Descriptions.Reader;
        var first = await reader.ReadAsync(token).ConfigureAwait(false);
        return await ReadDescriptionAsync(first, reader.ReadAsync, token).ConfigureAwait(false);
    }

    private static async Task<string> ReadDescriptionAsync(DirectCallSignal first,
        Func<CancellationToken, ValueTask<DirectCallSignal>> readFragment, CancellationToken token)
    {
        if (first.Part != 0) throw new IOException("Incomplete media description.");
        var description = new System.Text.StringBuilder(first.Description);
        for (var i = 1; i < first.Count; i++)
        {
            var fragment = await readFragment(token).ConfigureAwait(false);
            if (fragment.Part != i || fragment.Count != first.Count)
                throw new IOException("Invalid media description.");
            description.Append(fragment.Description);
        }

        return description.ToString();
    }

    /// <summary>Owns one call's consent, negotiation, route and cancellation.</summary>
    private sealed class ActiveDirectCall(
        DirectMessageInbox inbox,
        DirectCallPeer peer,
        Guid id,
        bool incoming,
        CancellationToken applicationToken)
    {
        internal DirectMessageInbox Inbox { get; } = inbox;
        internal DirectCallPeer Peer { get; set; } = peer;
        internal Guid Id { get; } = id;
        internal bool Incoming { get; } = incoming;

        internal CancellationTokenSource Cancel { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(applicationToken);

        internal TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> AnswerConfirmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource LeaseGranted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource MediaReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<string> RemoteIceGeneration { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<PionAddIceCandidate> CandidateSink { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Channel<DirectCallSignal> Descriptions { get; } =
            Channel.CreateBounded<DirectCallSignal>(DirectCallSignal.MaximumFragments);

        internal DirectCallRemoteCandidates IceCandidates { get; } = new();

        internal Channel<PionDirectIceCandidate> LocalIceCandidates { get; } =
            Channel.CreateBounded<PionDirectIceCandidate>(
                new BoundedChannelOptions(DirectCallSignal.MaximumIceCandidates + 1)
                { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

        internal DirectCallRecoveryQueue RecoveryEvents { get; } = new();

        internal DirectCallOverview Overview { get; set; } = new(id, peer.Key, peer.Name,
            incoming ? DirectCallState.Incoming : DirectCallState.Calling, DirectCallRoute.Unknown);

        internal Task Completion { get; set; } = Task.CompletedTask;
        internal DirectCallSignalKind? Terminal { get; set; } = DirectCallSignalKind.End;
        internal bool InvitationAccepted { get; set; }
        internal string? RemoteError { get; set; }
        internal bool RemoteIceComplete { get; set; }
        internal int IceRestartStarted;
        internal GlobalMediaCoordinator? Media { get; set; }
    }
}
