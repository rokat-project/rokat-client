using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Media;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Connects and leaves voice rooms and reconciles available channels.</summary>
public sealed partial class VoiceViewModel
{
    internal Guid? LeavingVoiceSessionId { get; private set; }

    /// <summary>Refreshes permissions for an existing room without starting the media subsystem.</summary>
    internal void RefreshAfterModeration(ServerContext context)
    {
        if (_media is { } media) _ = media.RefreshAfterModerationAsync(context);
    }

    /// <summary>Creates and joins a temporary room within the same serialized desktop media transition.</summary>
    public async Task<CreateTemporaryRoomResponse?> CreateTemporaryRoomAsync(ServerContextEntry entry, string name,
        CancellationToken cancellationToken)
    {
        CreateTemporaryRoomResponse? result = null;
        var leaveVersion = Interlocked.Read(ref _leaveVersion);
        var attemptVersion = Interlocked.Read(ref _joinAttemptVersion);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = cancellation.Token;
        await RunRoomJoinAsync(name, async progress =>
        {
            lock (_joinSync)
            {
                token.ThrowIfCancellationRequested();
                if (leaveVersion != Interlocked.Read(ref _leaveVersion) ||
                    attemptVersion != Interlocked.Read(ref _joinAttemptVersion)) throw new OperationCanceledException();
                _joinCancellation = cancellation;
            }

            try
            {
                var media = await GetMediaAsync().ConfigureAwait(false);
                progress.Stage = MediaJoinStage.AudioDevices;
                await RefreshDevicesAsync(applyAfterRefresh: true).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                result = await media.CreateTemporaryRoomAsync(entry, name, progress, token).ConfigureAwait(false);
                _voiceContext = entry;
            }
            finally
            {
                lock (_joinSync)
                {
                    if (ReferenceEquals(_joinCancellation, cancellation))
                        _joinCancellation = null;
                }
            }
        }).ConfigureAwait(true);
        return result;
    }

    public void SelectContext(ServerContextEntry? context)
    {
        _context = context;
        Interlocked.Increment(ref _selectionVersion);
        Channels.Clear();
        SelectedChannel = null;
        UpdateCommands();
        ApplyChannelSnapshot();
    }

    public async Task DisconnectContextAsync(ServerContextEntry entry)
    {
        if (_media?.CurrentVoice?.Server == entry.Key) await _media.LeaveAsync().ConfigureAwait(false);
    }

    internal async Task<GlobalMediaCoordinator> GetDirectCallMediaAsync(CancellationToken token)
    {
        // The invitation was sent or accepted; do not wait behind a superseded room admission.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            CancelRoomSelection();
        });
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var media = await GetMediaAsync().ConfigureAwait(false);
            if (media.CurrentVoice is null)
                await RefreshDevicesAsync(applyAfterRefresh: true).ConfigureAwait(false);
            return media;
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task<GlobalMediaCoordinator> GetMediaAsync()
    {
        if (_media is not null) return _media;
        var media = await _create(_lifetime.Token).ConfigureAwait(false);
        // GetMediaAsync and recording admission share _operations. Close the gate before exposing the new media.
        foreach (var recording in _pendingRecordings)
            recording.Suppression = await media.SuppressMicrophoneForVoiceMessageAsync().ConfigureAwait(false);
        _pendingRecordings.Clear();
        media.SoundRequested += OnVoiceSoundRequested;
        media.Changed += OnMediaChanged;
        media.SpeakingChanged += OnSpeakingChanged;
        _media = media;
        media.SetPushToTalkLatch(_hotkey);
        if (Video is not null) await Dispatcher.UIThread.InvokeAsync(() => Video.Attach(media));
        media.SetMuted(Muted);
        media.SetDeafened(Deafened);
        media.SetPushToTalkEnabled(PushToTalk);
        media.SetPushToTalkPressed(!IsAssigningPushToTalkKey && IsCurrentPushToTalkPressed(_hotkey.Current));
        media.SetMicrophoneGain((float)(MicrophoneVolume / 100));
        media.SetMicrophoneActivation(BuildMicrophoneActivation());
        media.SetDpdfNetEnabled(DpdfNetEnabled);
        media.SetDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb);
        media.SetWebRtcSettings(BuildWebRtcSettings());
        media.SetOutputGain((float)(OutputVolume / 100));
        media.SetComfortNoiseGain(ComfortNoiseGain);
        media.SetMicrophoneTestMuted(_microphoneTest is not null);
        return media;
    }

    private async Task JoinAsync(ServerContextEntry entry, ChannelSummary channel, long leaveVersion,
        long attemptVersion, bool prepareDevices, MediaJoinProgress progress, CancellationToken navigationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, navigationToken);
        lock (_joinSync)
        {
            if (leaveVersion != Interlocked.Read(ref _leaveVersion) ||
                attemptVersion != Interlocked.Read(ref _joinAttemptVersion))
                throw new OperationCanceledException();
            _joinCancellation = cancellation;
        }

        try
        {
            var media = await GetMediaAsync().ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (prepareDevices && !channel.IsAfk)
            {
                progress.Stage = MediaJoinStage.AudioDevices;
                await RefreshDevicesAsync(applyAfterRefresh: true).ConfigureAwait(false);
            }

            await media.JoinAsync(entry, channel.Id, channel.Name, channel.IsAfk, progress, cancellation.Token)
                .ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (media.CurrentVoice is { } joined && joined.Server == entry.Key)
            {
                _voiceContext = entry;
                _logger.Information("Voice joined. InstanceId={InstanceId} ChannelId={ChannelId} SessionId={SessionId}",
                    joined.Server.InstanceId, joined.ChannelId, joined.SessionId);
            }
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation.Token);
        }
        finally
        {
            lock (_joinSync)
            {
                if (ReferenceEquals(_joinCancellation, cancellation))
                    _joinCancellation = null;
            }
        }
    }

    /// <summary>Stops the current or pending voice join before another desktop media runtime starts.</summary>
    private async Task LeaveVoiceAsync()
    {
        var previous = _media?.CurrentVoice;
        CancelRoomSelection();
        if (_media is not null)
            try
            {
                await _media.LeaveAsync().ConfigureAwait(true);
                _operationError = null;
                _logger.Information("Voice left. InstanceId={InstanceId} ChannelId={ChannelId} SessionId={SessionId}",
                    previous?.Server.InstanceId, previous?.ChannelId, previous?.SessionId);
            }
            catch (Exception exception)
            {
                _operationError = new OperationError((exception as AppApiException)?.ServerCode ?? "Unavailable");
                _logger.WriteSafeFailure(exception, "Voice.Leave", instanceId: previous?.Server.InstanceId,
                    channelId: previous?.ChannelId, sessionId: previous?.SessionId);
            }

        RefreshPresentation();
    }

    private void CancelRoomSelection()
    {
        LeavingVoiceSessionId = CurrentVoiceSession?.SessionId;
        lock (_joinSync)
        {
            Interlocked.Increment(ref _leaveVersion);
            Interlocked.Increment(ref _joinAttemptVersion);
            _joinCancellation?.Cancel();
        }
        JoiningRoomName = null;
        OnPropertyChanged(nameof(LeaveRequestVersion));
    }

    /// <summary>Shares the authenticated chat's channel metadata with voice discovery and room settings.</summary>
    public void UpdateServerChannels(Guid instanceId, Guid userId, IReadOnlyCollection<ChannelSummary> channels)
    {
        if (_disposed) return;
        _serverChannels[(instanceId, userId)] = channels;
        ApplyChannelSnapshot();
        RefreshCurrentChannelSettings();
    }

    private void ApplyChannelSnapshot()
    {
        var entry = _context;
        var channels = entry?.IsConnected == true &&
                       _serverChannels.TryGetValue((entry.InstanceId, entry.UserId), out var snapshot)
            ? snapshot.Where(item => item is { Type: ChannelType.Voice, IsArchived: false })
                .OrderBy(item => item.Position).ThenBy(item => item.Name, StringComparer.CurrentCulture).ToArray()
            : [];
        if (Channels.SequenceEqual(channels)) return;
        var id = SelectedChannel?.Id;
        Channels.Clear();
        foreach (var channel in channels) Channels.Add(channel);
        SelectedChannel = Channels.FirstOrDefault(item => item.Id == id) ?? Channels.FirstOrDefault();
    }
}
