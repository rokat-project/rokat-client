using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Transport;
using Rokat.Media;
using Rokat.Media.Pion;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Restarts ICE on the existing personal call using its encrypted signaling channel.</summary>
public sealed partial class DirectMessageService
{
    private static readonly TimeSpan CallRelayRefreshInterval = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan CallRelayRefreshRetry = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RestartSignalInterval = TimeSpan.FromSeconds(2);

    private async Task MaintainCallRecoveryAsync(ActiveDirectCall call, PionMediaSession session, CancellationToken token)
    {
        var round = 0;
        string? lastAnswer = null;
        var refreshedAt = _callClock.GetTimestamp();
        while (true)
        {
            var (signal, refreshRelay) = await ReadCallRecoveryTriggerAsync(call, refreshedAt, token).ConfigureAwait(false);
            if (signal is null && !refreshRelay && session.State != MediaConnectionState.Reconnecting) continue;
            if (signal is not null && (call.Incoming
                    ? signal.Kind != DirectCallSignalKind.RestartOffer || signal.Part != 0 || signal.RestartRound < round
                    : signal.Kind != DirectCallSignalKind.RestartNeeded || signal.RestartRound != round)) continue;

            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
            recovery.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = recovery.Token;
            var localRestart = signal is null && !refreshRelay;
            var nativeRestartStarted = false;
            try
            {
                if (call.Incoming)
                {
                    if (signal is null)
                    {
                        signal = await RetrySignalAsync<DirectCallSignal?>(async () =>
                        {
                            if (session.State == MediaConnectionState.Connected) return null;
                            await call.Inbox.SendCallSignalAsync(call.Peer,
                                new DirectCallSignal(call.Id, DirectCallSignalKind.RestartNeeded, RestartRound: round), ct).ConfigureAwait(false);
                            using var response = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            response.CancelAfter(RestartSignalInterval);
                            while (true)
                            {
                                var offer = await call.RecoveryEvents.ReadSignalAsync(response.Token).ConfigureAwait(false);
                                if (offer is { Kind: DirectCallSignalKind.RestartOffer, Part: 0 } && offer.RestartRound > round)
                                    return offer;
                            }
                        }, ct).ConfigureAwait(false);
                        if (signal is null) continue;
                    }
                    if (signal.RestartRound > round)
                    {
                        var remote = await ReadRestartDescriptionAsync(call, signal, ct).ConfigureAwait(false);
                        var ice = await RetrySignalAsync(() => call.Inbox.PrepareCallIceAsync(ct), ct).ConfigureAwait(false);
                        Volatile.Write(ref call.IceRestartStarted, 1);
                        nativeRestartStarted = true;
                        var answer = await session.CreateDirectIceDescriptionAsync(ice.Servers,
                            FilterCallDescription(ice, remote, local: false), ct).ConfigureAwait(false);
                        lastAnswer = FilterCallDescription(ice, answer, local: true);
                        round = signal.RestartRound;
                    }
                    // Repeat the same answer while ICE is checking. Each SDP is applied to Pion once.
                    do
                    {
                        await RetrySignalAsync(async () =>
                        {
                            await SendDescriptionAsync(call, DirectCallSignalKind.RestartAnswer, round, lastAnswer!, ct)
                                .ConfigureAwait(false);
                            return true;
                        }, ct).ConfigureAwait(false);
                        if (session.State != MediaConnectionState.Reconnecting) break;
                        await Task.Delay(RestartSignalInterval, ct).ConfigureAwait(false);
                    } while (session.State == MediaConnectionState.Reconnecting);
                }
                else
                {
                    DirectMessageCallIce? ice;
                    try
                    {
                        ice = refreshRelay ? await call.Inbox.PrepareCallIceAsync(ct).ConfigureAwait(false) :
                            await RetrySignalAsync<DirectMessageCallIce?>(async () =>
                            {
                                if (localRestart && session.State != MediaConnectionState.Reconnecting) return null;
                                return await call.Inbox.PrepareCallIceAsync(ct).ConfigureAwait(false);
                            }, ct).ConfigureAwait(false);
                        if (refreshRelay && ice is not null && !ice.Servers.Any(server => server.Username is not null))
                            throw new InvalidOperationException("No TURN endpoint is available for ICE renewal.");
                    }
                    catch (Exception error) when (refreshRelay && !token.IsCancellationRequested &&
                        error is AppApiException or DirectMessageActionException or InvalidOperationException or OperationCanceledException
                            or IOException or HttpRequestException or TimeoutException)
                    {
                        _logger.WriteSafeFailure(error, "DirectCall.RefreshRelay", instanceId: call.Peer.Key.InstanceId);
                        continue;
                    }
                    if (ice is null || localRestart && session.State != MediaConnectionState.Reconnecting ||
                        refreshRelay && !IsCallUsingRelay(call)) continue;
                    Volatile.Write(ref call.IceRestartStarted, 1);
                    nativeRestartStarted = true;
                    var offer = await session.CreateDirectIceDescriptionAsync(ice.Servers, null, ct).ConfigureAwait(false);
                    offer = FilterCallDescription(ice, offer, local: true);
                    round++;
                    var answer = await RetrySignalAsync(async () =>
                    {
                        await SendDescriptionAsync(call, DirectCallSignalKind.RestartOffer, round, offer, ct).ConfigureAwait(false);
                        using var response = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        response.CancelAfter(RestartSignalInterval);
                        var first = await ReadRestartFragmentAsync(call, DirectCallSignalKind.RestartAnswer, round,
                            response.Token).ConfigureAwait(false);
                        return await ReadRestartDescriptionAsync(call, first, response.Token).ConfigureAwait(false);
                    }, ct).ConfigureAwait(false);
                    await session.ApplyDirectIceAnswerAsync(FilterCallDescription(ice, answer, local: false), ct)
                        .ConfigureAwait(false);
                }
                if (session.State != MediaConnectionState.Connected)
                    throw new DirectMessageActionException(_getText("DirectCallErrorMediaLost"));
                refreshedAt = _callClock.GetTimestamp();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (localRestart && !nativeRestartStarted && session.State == MediaConnectionState.Connected)
                    continue;
                throw new DirectMessageActionException(_getText("DirectCallErrorMediaLost"));
            }
        }
    }

    private static async Task<T> RetrySignalAsync<T>(Func<Task<T>> operation, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return await operation().ConfigureAwait(false); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is OperationCanceledException or TimeoutException or HttpRequestException or IOException or
                    System.Net.WebSockets.WebSocketException or AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout })
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            }
        }
    }

    private async Task<(DirectCallSignal? Signal, bool RefreshRelay)> ReadCallRecoveryTriggerAsync(
        ActiveDirectCall call, long refreshedAt, CancellationToken token)
    {
        var events = call.RecoveryEvents;
        if (call.Incoming) return (await events.ReadTriggerAsync(token).ConfigureAwait(false), false);

        while (true)
        {
            var remaining = CallRelayRefreshInterval - _callClock.GetElapsedTime(refreshedAt);
            using var deadline = new CancellationTokenSource(
                remaining > TimeSpan.Zero ? remaining : CallRelayRefreshRetry, _callClock);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try
            {
                return (await events.ReadTriggerAsync(wait.Token).ConfigureAwait(false), false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                if (IsCallUsingRelay(call)) return (null, true);
            }
        }
    }

    private bool IsCallUsingRelay(ActiveDirectCall call)
    {
        lock (_callGate) return call.Overview.Route == DirectCallRoute.Relay;
    }

    private static async Task<string> ReadRestartDescriptionAsync(ActiveDirectCall call, DirectCallSignal first,
        CancellationToken token)
    {
        var fragments = new string?[first.Count];
        fragments[first.Part] = first.Description;
        var received = 1;
        while (received < fragments.Length)
        {
            var fragment = await ReadRestartFragmentAsync(call, first.Kind, first.RestartRound, token)
                .ConfigureAwait(false);
            if (fragment.Count != fragments.Length) throw new IOException("Invalid media description.");
            if (fragments[fragment.Part] is not null) continue;
            fragments[fragment.Part] = fragment.Description;
            received++;
        }

        return string.Concat(fragments);
    }

    private static async ValueTask<DirectCallSignal> ReadRestartFragmentAsync(ActiveDirectCall call,
        DirectCallSignalKind kind, int round, CancellationToken token)
    {
        while (true)
        {
            var signal = await call.RecoveryEvents.ReadSignalAsync(token).ConfigureAwait(false);
            if (signal.Kind == kind && signal.RestartRound == round) return signal;
        }
    }
}
