using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.DirectMessages;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Exchanges bounded, encrypted ICE candidate batches for the initial call negotiation.</summary>
public sealed partial class DirectMessageService
{
    private async Task SendLocalIceCandidatesAsync(ActiveDirectCall call, DirectMessageCallIce ice,
        CancellationToken token)
    {
        var reader = call.LocalIceCandidates.Reader;
        var batch = new List<string>(DirectCallSignal.MaximumBatchCandidates);
        var candidateCount = 0;
        var characters = 0;
        string? generation = null;

        try
        {
            while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                await Task.Delay(IceCandidateBatchDelay, token).ConfigureAwait(false);
                while (reader.TryRead(out var candidate))
                {
                    if (Volatile.Read(ref call.IceRestartStarted) != 0) return;
                    generation ??= candidate.UsernameFragment;
                    if (!string.Equals(candidate.UsernameFragment, generation, StringComparison.Ordinal)) continue;
                    if (candidate.Candidate.Length == 0)
                    {
                        await FlushAsync().ConfigureAwait(false);
                        await SendSignalAsync(new DirectCallSignal(call.Id, DirectCallSignalKind.IceComplete,
                            IceUsernameFragment: generation)).ConfigureAwait(false);
                        return;
                    }
                    if (!ice.AllowsCandidate(candidate.Candidate)) continue;
                    if (++candidateCount > DirectCallSignal.MaximumIceCandidates)
                        throw new InvalidDataException("Too many initial ICE candidates.");
                    if (batch.Count == DirectCallSignal.MaximumBatchCandidates ||
                        characters + candidate.Candidate.Length > DirectCallSignal.FragmentSize)
                        await FlushAsync().ConfigureAwait(false);
                    batch.Add(candidate.Candidate);
                    characters += candidate.Candidate.Length;
                }
                await FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "DirectCall.IceSignal", instanceId: call.Peer.Key.InstanceId);
            await call.Cancel.CancelAsync();
        }
        return;

        // Late candidates may still be gathering after the direct route starts carrying media.
        // The call lease controls suspension/termination while the signaling channel reconnects.
        Task SendSignalAsync(DirectCallSignal signal) => RetrySignalAsync(async () =>
        {
            if (Volatile.Read(ref call.IceRestartStarted) == 0)
                await call.Inbox.SendCallSignalAsync(call.Peer, signal, token).ConfigureAwait(false);
            return true;
        }, token);

        async Task FlushAsync()
        {
            if (batch.Count == 0) return;
            await SendSignalAsync(new DirectCallSignal(call.Id, DirectCallSignalKind.IceCandidates,
                Candidates: [.. batch], IceUsernameFragment: generation)).ConfigureAwait(false);
            batch.Clear();
            characters = 0;
        }
    }

    private async Task ReceiveRemoteIceCandidatesAsync(ActiveDirectCall call, DirectMessageCallIce ice,
        CancellationToken token)
    {
        try
        {
            var generation = await call.RemoteIceGeneration.Task.WaitAsync(token).ConfigureAwait(false);
            var addCandidate = await call.CandidateSink.Task.WaitAsync(token).ConfigureAwait(false);
            await foreach (var candidate in call.IceCandidates.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref call.IceRestartStarted) != 0) return;
                if (candidate.UsernameFragment != generation) continue;
                if (candidate.Candidate.Length == 0)
                {
                    lock (_callGate) call.RemoteIceComplete = true;
                    await addCandidate(candidate, token).ConfigureAwait(false);
                    return;
                }
                if (ice.AllowsCandidate(candidate.Candidate))
                    await addCandidate(candidate, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "DirectCall.IceCandidate", instanceId: call.Peer.Key.InstanceId);
            await call.Cancel.CancelAsync();
        }
    }
}
