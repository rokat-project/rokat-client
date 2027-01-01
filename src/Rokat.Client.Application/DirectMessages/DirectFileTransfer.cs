using System.Security.Cryptography;
using System.Threading.Channels;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.DirectMessages;
using Serilog;
using Serilog.Events;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Runs a single direct transfer outside the inbox lock and keeps its authorization lease alive.</summary>
internal sealed class DirectFileTransfer : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Uri? _authenticatedOrigin;
    private readonly CancellationToken _token;
    private readonly byte[] _key;
    private readonly Func<DirectMessageFileSignal, CancellationToken, Task> _send;
    private readonly Func<CancellationToken, Task<bool>> _renew;
    private readonly Action<DirectFileTransfer, DirectFileState> _update;
    private readonly Func<DirectFileTransfer, DirectFileState, Task> _complete;
    private readonly Lock _peerGate = new();
    private Guid _peerInboxId;
    private long _peerGeneration;
    private DirectMessagePublicIdentity _peerIdentity;
    private readonly Channel<DirectMessageFileSignal> _signals = Channel.CreateBounded<DirectMessageFileSignal>(32);
    private int _started;
    private int _disposed;
    private DirectFileState _stopState = DirectFileState.Cancelled;
    private int _terminalFailureLogged;

    public DirectFileTransfer(Guid peerId, Guid peerInboxId, long peerGeneration, DirectMessagePublicIdentity peerIdentity,
        DirectFileBatch batch, byte[] key,
        bool incoming, Func<DirectMessageFileSignal, CancellationToken, Task> send,
        Func<CancellationToken, Task<bool>> renew, Action<DirectFileTransfer, DirectFileState> update,
        Func<DirectFileTransfer, DirectFileState, Task> complete, CancellationToken lifetime, Uri? authenticatedOrigin = null)
    {
        _authenticatedOrigin = authenticatedOrigin;
        PeerId = peerId;
        _peerInboxId = peerInboxId;
        _peerGeneration = peerGeneration;
        _peerIdentity = peerIdentity;
        Batch = batch;
        Incoming = incoming;
        _key = key;
        _send = send;
        _renew = renew;
        _update = update;
        _complete = complete;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _token = _lifetime.Token;
    }

    public Guid PeerId { get; }
    internal (Guid InboxId, long Generation, DirectMessagePublicIdentity Identity) GetPeerRoute()
    {
        lock (_peerGate) return (_peerInboxId, _peerGeneration, _peerIdentity);
    }
    internal void SetPeer(DirectMessageDeviceDto device)
    {
        lock (_peerGate)
        {
            _peerInboxId = device.InboxId;
            _peerGeneration = device.Generation;
            _peerIdentity = device.Identity;
        }
    }
    public Guid Id => Batch.Id;
    public bool Incoming { get; }
    public string? AcceptedDeviceName { get; set; }
    internal bool AcceptedElsewhere { get; set; }
    internal DirectFileBatch Batch { get; }

    public void RunSender(DirectMessageCapabilityDto capabilities) =>
        Start(capabilities, null);

    public void RunReceiver(DirectMessageCapabilityDto capabilities, string directory) =>
        Start(capabilities, directory);

    /// <summary>Freezes consent before the relay can deliver it, even if its response never returns.</summary>
    internal async Task RelayAcceptanceAsync(int[] indices, Func<DirectMessageFileSignal, Task> relay)
    {
        if (!Incoming) throw new InvalidOperationException("Only a recipient can accept an offer.");
        Batch.Accept(indices);
        try
        {
            _update(this, DirectFileState.Connecting);
            await relay(new DirectMessageFileSignal(Id, DirectMessageFileSignalKind.Accept)
            {
                AcceptedFiles = indices
            }).ConfigureAwait(false);
        }
        catch
        {
            // An earlier attempt may already have reached the sender. A different selection needs a new offer.
            Cancel(DirectFileState.Failed);
            throw;
        }
    }

    public void ExpireOffer() => _ = ExpireOfferAsync();

    private async Task ExpireOfferAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(65), _token).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
                await FinishAsync(DirectFileState.Failed).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
    }

    public void Handle(DirectMessageFileSignal signal)
    {
        if (signal.Kind == DirectMessageFileSignalKind.SkipFile)
        {
            if (!Incoming && signal.FileIndex is { } index && Batch.RequestSkip(index))
                _update(this, DirectFileState.Transferring);
            return;
        }
        if (signal.Kind is DirectMessageFileSignalKind.Reject or DirectMessageFileSignalKind.Cancel)
        {
            Cancel(signal.Kind == DirectMessageFileSignalKind.Reject ? DirectFileState.Declined : DirectFileState.Cancelled);
            return;
        }
        if (_signals.Writer.TryWrite(signal)) return;

        if (Volatile.Read(ref _disposed) == 0)
            LogTerminalFailure(new InvalidOperationException("Direct file signal queue is unavailable."), "SignalQueueFull");
        Cancel(DirectFileState.Failed);
    }

    public void Cancel(DirectFileState state = DirectFileState.Cancelled)
    {
        _stopState = state;
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { return; }
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
            _ = Task.Run(() => FinishAsync(state), CancellationToken.None);
    }

    private void Start(DirectMessageCapabilityDto capabilities, string? directory)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        _ = Task.Run(() => RunAsync(capabilities, directory), CancellationToken.None);
    }

    private async Task RunAsync(DirectMessageCapabilityDto capabilities, string? directory)
    {
        var final = DirectFileState.Failed;
        var phase = "Negotiation";
        Exception? failure = null;
        Task? lease = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_token);
            handshake.CancelAfter(TimeSpan.FromSeconds(65));
            var candidates = new List<(string Value, string? Mid)>();
            var accepted = await WaitForAsync(Incoming ? DirectMessageFileSignalKind.Offer :
                DirectMessageFileSignalKind.Accept, candidates, handshake.Token).ConfigureAwait(false);
            if (!Incoming) Batch.Accept(accepted.AcceptedFiles);
            _update(this, DirectFileState.Connecting);
            lease = MaintainLeaseAsync();
            var stun = Uri.TryCreate(capabilities.StunUrl, UriKind.Absolute, out var stunUri) && stunUri.Scheme == "stun"
                ? stunUri : null;
            var turn = capabilities.TurnServer;
            await using var channel = Incoming
                ? await DirectMessageDataChannelSession.CreateAnswerAsync(stun, turn?.Urls, turn?.Username,
                    turn?.Credential, turn?.RelayPortMin, turn?.RelayPortMax,
                    accepted.Description ?? throw new IOException("An ICE offer is required."),
                    handshake.Token, _authenticatedOrigin)
                    .ConfigureAwait(false)
                : await DirectMessageDataChannelSession.CreateOfferAsync(stun, turn?.Urls, turn?.Username,
                    turn?.Credential, turn?.RelayPortMin, turn?.RelayPortMax, handshake.Token, _authenticatedOrigin)
                    .ConfigureAwait(false);
            using var negotiation = CancellationTokenSource.CreateLinkedTokenSource(handshake.Token);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nativeEvents = RelayEventsAsync(channel, ready, negotiation.Token, _token);
            var signals = ReceiveIceAsync(channel, candidates, negotiation.Token);
            try
            {
                var resolved = await Task.WhenAny(ready.Task, nativeEvents, signals).ConfigureAwait(false);
                await resolved.ConfigureAwait(false);
                if (!ready.Task.IsCompletedSuccessfully)
                    throw new IOException("The direct file route could not be set up.");
                handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                await Batch.TransferAsync(channel, directory, _key, finalizing =>
                {
                    phase = finalizing ? (Incoming ? "Save" : "Receipt") : "Transfer";
                    _update(this, DirectFileState.Transferring);
                }, _token).ConfigureAwait(false);
                final = DirectFileState.Completed;
            }
            finally
            {
                await negotiation.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(nativeEvents, signals).ConfigureAwait(false); }
                catch (OperationCanceledException) when (negotiation.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            if (final != DirectFileState.Completed) final = _stopState;
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 39 or 112)
        {
            final = DirectFileState.StorageFull;
            failure = exception;
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidDataException)
        {
            final = DirectFileState.FileInvalid;
            failure = exception;
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            if (lease is not null) await lease.ConfigureAwait(false);
            // The peer can close the invitation before the final receipt's DataChannel close reaches us.
            if (Incoming && Batch.AllSelectedFilesResolved) final = DirectFileState.Completed;
            if (failure is not null && final != DirectFileState.Completed)
                LogTerminalFailure(failure, phase, final);
            await FinishAsync(final).ConfigureAwait(false);
        }
    }

    private void LogTerminalFailure(Exception error, string stage, DirectFileState state = DirectFileState.Failed)
    {
        if (Interlocked.Exchange(ref _terminalFailureLogged, 1) != 0) return;
        Log.Logger.WriteSafeFailure(error, "DirectMessage.FileTransfer", LogEventLevel.Error,
            stage: stage, failureCode: $"{(Incoming ? "Incoming" : "Outgoing")}.{state}");
    }

    internal async Task<DirectMessageFileSignal> WaitForAsync(DirectMessageFileSignalKind kind,
        List<(string Value, string? Mid)> candidates, CancellationToken token)
    {
        while (true)
        {
            var signal = await _signals.Reader.ReadAsync(token).ConfigureAwait(false);
            if (signal.Kind == kind && (kind != DirectMessageFileSignalKind.Offer ||
                    !string.IsNullOrWhiteSpace(signal.Description))) return signal;
            if (signal is { Kind: DirectMessageFileSignalKind.Candidate, Candidate: { } candidate } &&
                candidates.Count < 32)
                candidates.Add((candidate, signal.Mid));
        }
    }

    private async Task RelayEventsAsync(DirectMessageDataChannelSession channel, TaskCompletionSource ready,
        CancellationToken negotiation, CancellationToken lifetime)
    {
        try
        {
            await foreach (var update in channel.Events(negotiation).ConfigureAwait(false))
            {
                switch (update.Kind)
                {
                    case DirectMessageDataChannelEventKind.LocalDescription:
                        await _send(new DirectMessageFileSignal(Id, Incoming ? DirectMessageFileSignalKind.Answer : DirectMessageFileSignalKind.Offer,
                            Description: update.First), negotiation).ConfigureAwait(false);
                        break;
                    case DirectMessageDataChannelEventKind.LocalCandidate:
                        await _send(new DirectMessageFileSignal(Id, DirectMessageFileSignalKind.Candidate, Candidate: update.First,
                            Mid: update.Second), negotiation).ConfigureAwait(false);
                        break;
                    case DirectMessageDataChannelEventKind.DataChannelReady:
                        ready.TrySetResult();
                        break;
                    case DirectMessageDataChannelEventKind.DataChannelClosed:
                        if (!ready.Task.IsCompletedSuccessfully)
                            throw new IOException("The direct file connection closed before it was ready.");
                        break;
                    case DirectMessageDataChannelEventKind.Error:
                        throw new IOException("The direct file connection closed.");
                    case DirectMessageDataChannelEventKind.DataChannelCreated or
                        DirectMessageDataChannelEventKind.PeerState or DirectMessageDataChannelEventKind.SelectedCandidatePair:
                        // These notifications do not affect file negotiation.
                        break;
                }
            }
        }
        catch when (ready.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested &&
                    !negotiation.IsCancellationRequested)
        {
            Cancel(DirectFileState.Failed);
            throw;
        }
    }

    private async Task ReceiveIceAsync(DirectMessageDataChannelSession channel,
        List<(string Value, string? Mid)> candidates, CancellationToken token)
    {
        var remoteReady = Incoming;
        if (remoteReady)
        {
            foreach (var candidate in candidates) channel.AddRemoteCandidate(candidate.Value, candidate.Mid);
            candidates.Clear();
        }
        await foreach (var signal in _signals.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (!remoteReady && signal is { Kind: DirectMessageFileSignalKind.Answer, Description: { } sdp })
            {
                channel.SetRemoteDescription(sdp, "answer");
                remoteReady = true;
                foreach (var candidate in candidates) channel.AddRemoteCandidate(candidate.Value, candidate.Mid);
                candidates.Clear();
            }
            else if (signal is { Kind: DirectMessageFileSignalKind.Candidate, Candidate: { } candidate })
            {
                if (remoteReady) channel.AddRemoteCandidate(candidate, signal.Mid);
                else if (candidates.Count < 32) candidates.Add((candidate, signal.Mid));
            }
        }
    }

    private async Task MaintainLeaseAsync()
    {
        var lastPositiveRenewal = Environment.TickCount64;
        try
        {
            while (!_token.IsCancellationRequested)
            {
                if (Environment.TickCount64 - lastPositiveRenewal >= TimeSpan.FromSeconds(6).TotalMilliseconds)
                {
                    Cancel(DirectFileState.AccessLost);
                    return;
                }
                using var request = CancellationTokenSource.CreateLinkedTokenSource(_token);
                var remainingLease = TimeSpan.FromSeconds(6) - TimeSpan.FromMilliseconds(Environment.TickCount64 - lastPositiveRenewal);
                request.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(3000, remainingLease.TotalMilliseconds))));
                try
                {
                    if (!await _renew(request.Token).ConfigureAwait(false) ||
                        Environment.TickCount64 - lastPositiveRenewal >= TimeSpan.FromSeconds(6).TotalMilliseconds)
                    {
                        Cancel(DirectFileState.AccessLost);
                        return;
                    }
                    lastPositiveRenewal = Environment.TickCount64;
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (IsTransientLeaseFailure(exception) &&
                    Environment.TickCount64 - lastPositiveRenewal < TimeSpan.FromSeconds(6).TotalMilliseconds)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _token).ConfigureAwait(false);
                    continue;
                }
                await Task.Delay(TimeSpan.FromSeconds(3), _token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            if (!_token.IsCancellationRequested) Cancel(DirectFileState.AccessLost);
        }
    }

    private static bool IsTransientLeaseFailure(Exception exception) =>
        exception is IOException or TimeoutException or OperationCanceledException;

    private async Task FinishAsync(DirectFileState state)
    {
        try { await _complete(this, state).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (IOException error)
        {
            LogTerminalFailure(error, "Finalize");
            _update(this, DirectFileState.Failed);
        }
        catch (Exception error)
        {
            LogTerminalFailure(error, "Finalize");
            throw;
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CryptographicOperations.ZeroMemory(_key);
        _lifetime.Dispose();
        Batch.Dispose();
    }

    /// <summary>Throttles cross-thread progress changes while keeping the final byte count.</summary>
    internal sealed class TransferProgress(long size, Action<long> update) : IProgress<long>
    {
        private long _lastUpdate;
        private bool _reportedFullSize;

        public void Report(long value)
        {
            var now = Environment.TickCount64;
            if (_reportedFullSize || value < size && now - _lastUpdate < 150) return;
            _reportedFullSize = value == size;
            _lastUpdate = now;
            update(value);
        }
    }
}
