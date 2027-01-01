using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Media;
using Rokat.Media.Audio;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Media;

/// <summary>Runs private calls on the shared microphone, playback and screen capture pipeline.</summary>
public sealed partial class GlobalMediaCoordinator
{
    private static readonly string[] DirectCallSources = ["microphone", "screen_share", "screen_share_audio"];
    private volatile CurrentVoiceSession? _directCall;
    private sealed record DirectCallReservation(Guid Id, Func<Guid, CancellationToken, Task>? EndCall);
    private DirectCallReservation? _reservedDirectCall;
    private CancellationTokenSource? _directCallCommands;

    /// <summary>Identifies the current playback and capture context, including private calls.</summary>
    public CurrentVoiceSession? PlaybackSession => CurrentVoice ?? _directCall;

    public bool HasDirectCallConnection(Guid callId) =>
        _directCall?.SessionId == callId && _session.State is MediaConnectionState.Connected
            or MediaConnectionState.Reconnecting;

    /// <summary>Leaves the current room and keeps capture available to this call until it ends.</summary>
    public Task ReserveDirectCallAsync(Guid callId, CancellationToken cancellationToken) =>
        ReserveDirectCallAsync(callId, null, cancellationToken);

    /// <summary>Lets a manual room join end this specific call through its signaling owner once the room is ready.</summary>
    public async Task ReserveDirectCallAsync(Guid callId, Func<Guid, CancellationToken, Task>? endCall,
        CancellationToken cancellationToken)
    {
        var error = await BeginRoomDeparture(new DirectCallReservation(callId, endCall), cancellationToken)
            .ConfigureAwait(false);
        if (error == "MediaCleanupFailed") throw new InvalidOperationException("Could not close room media.");
    }

    private async Task<IPreparedMediaRoom> PrepareRoomDuringCallAsync(ServerContextEntry entry,
        MediaSessionGrantResponse grant, MediaJoinProgress progress, CancellationToken cancellationToken)
    {
        if (_session is not IMediaRoomPreparation preparation)
            throw new AppApiException(AppApiError.RequestFailed, "MediaUnavailable");
        if (SessionLifetimePolicy.IsExpired(grant.ExpiresAt,
                (_api as IServerClock)?.GetServerUtcNow(entry.ServerAddress)))
            throw new AppApiException(AppApiError.RequestFailed, "AdmissionExpired");

        progress.Stage = MediaJoinStage.Transport;
        return await preparation.PrepareRoomAsync(new Uri(grant.ServerUrl), grant.Token, entry.InstanceId,
            entry.Context.ServerIdentityKey ?? throw new InvalidOperationException("A trusted server identity is required."),
            entry.ServerAddress, cancellationToken).ConfigureAwait(false);
    }

    public async Task ConnectDirectCallAsync(ServerContextKey server, Guid callId, string peerName,
        Func<IMediaSession, CancellationToken, Task> connect, CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operations.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            lock (_requestSync)
            {
                // A pending room check must not prevent an already reserved call from connecting.
                if (CurrentVoice is not null || _directCall is not null ||
                    (_pendingJoin is not null && _reservedDirectCall?.Id != callId) ||
                    (_reservedDirectCall is { } owner && owner.Id != callId))
                    throw new InvalidOperationException("Media capture is already in use.");
                _directCall = new CurrentVoiceSession(server, string.Empty, Guid.Empty, peerName, callId, string.Empty);
                _directCallCommands = new CancellationTokenSource();
                _closeRequested = false;
            }

            State = GlobalMediaState.Joining;
            _otherAudioWorkerFailed = false;
            ErrorCode = null;
            _voice.SetTransitionMuted(true);
            SetPushToTalkPressed(false);
            try
            {
                await connect(_session, operation.Token).ConfigureAwait(false);
                await _voice.SetMicrophoneBitrateAsync(MicrophoneBitrateKbps, operation.Token).ConfigureAwait(false);
                await StartVoiceWithSelectedOutputAsync(true, new MediaJoinProgress(), operation.Token)
                    .ConfigureAwait(false);
                await RequireVideo().StartAsync(DirectCallSources, _outputId, operation.Token).ConfigureAwait(false);
                operation.Token.ThrowIfCancellationRequested();
                _microphoneDeviceFailed = false;
                ErrorCode = AudioDeviceError;
                State = GlobalMediaState.Connected;
                lock (_requestSync)
                {
                    if (!_closeRequested) _transitionMuteOwners.Remove(_closingTransition);
                    _voice.SetTransitionMuted(_transitionMuteOwners.Count != 0);
                }
                PublishChanged();
            }
            catch
            {
                await CloseCurrentCoreAsync().ConfigureAwait(false);
                State = GlobalMediaState.Idle;
                PublishChanged();
                throw;
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    // Private calls have no room grant to refresh. Restore capture on the current
    // transport without replacing the call or disturbing a running screen share.
    private async Task RestoreDirectCallMicrophoneAsync(CancellationToken cancellationToken)
    {
        if (_session.State != MediaConnectionState.Connected || !_voice.IsStarted ||
            _directCallCommands is not { IsCancellationRequested: false } commands) return;
        _voice.RetryRemotePlayback();
        if (_voice.IsMicrophonePublishing && !_voice.HasPlaybackReferenceFailure)
        {
            if (ErrorCode is "MicrophoneUnavailable" or "AudioDeviceUnavailable")
                RefreshDirectCallAudioError();
            return;
        }

        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, commands.Token);
        try
        {
            await EnsureMicrophoneAsync(pending.Token).ConfigureAwait(false);
            if (!pending.IsCancellationRequested) RefreshDirectCallAudioError();
        }
        catch (OperationCanceledException) when (commands.IsCancellationRequested)
        {
            // EndDirectCallAsync cancels capture before waiting for the operations gate.
        }
        catch (Exception error) when (!pending.IsCancellationRequested)
        {
            if (!_voice.IsMicrophonePublishing && ErrorCode != "MicrophoneUnavailable")
                OnWorkerFailed(this, new MediaWorkerFailedEventArgs("microphone recovery", error));
            throw;
        }
    }

    private void RefreshDirectCallAudioError()
    {
        if (ErrorCode is not (null or "MicrophoneUnavailable" or "AudioDeviceUnavailable")) return;
        var error = AudioDeviceError;
        if (error == ErrorCode) return;
        ErrorCode = error;
        PublishChanged();
    }

    /// <summary>Runs a media command while the specified private call owns the shared session.</summary>
    public async Task RunDirectCallCommandAsync(Guid callId, Func<IMediaSession, CancellationToken, Task> command,
        CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!HasDirectCallConnection(callId))
                throw new InvalidOperationException("The direct call no longer owns the media session.");
            await command(_session, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task EndDirectCallAsync(Guid callId)
    {
        lock (_requestSync)
        {
            if (_directCall?.SessionId != callId)
            {
                if (_reservedDirectCall?.Id == callId) _reservedDirectCall = null;
                return;
            }
            _voice.SetTransitionMuted(true);
            _directCallCommands?.Cancel();
        }

        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_directCall?.SessionId != callId) return;
            ErrorCode = await CloseCurrentCoreAsync().ConfigureAwait(false);
            State = GlobalMediaState.Idle;
            PublishChanged();
        }
        finally
        {
            lock (_requestSync)
            {
                if (_reservedDirectCall?.Id == callId) _reservedDirectCall = null;
            }
            _operations.Release();
        }
    }
}
