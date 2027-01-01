using System.Diagnostics;
using System.Runtime.CompilerServices;
using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;
using Rokat.Media.Frames;
using Rokat.Media.Input;

namespace Rokat.Media.Audio;

/// <summary>Connects microphone, APM, room publication and decoded remote tracks to one local output graph.</summary>
public sealed class VoiceMediaCoordinator : IAsyncDisposable, IMediaQueueDiagnostics
{
    private readonly IMediaSession _session;
    private readonly IMicrophoneCapture _microphone;
    private readonly IVoiceProcessor _processor;
    private readonly IAudioPlaybackMixer _playback;
    private readonly IAudioRenderReferenceSource _render;
    private readonly bool _ownsPlayback;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _remoteSync = new();
    private readonly Lock _privacySync = new();
    private readonly Dictionary<string, RemotePlayback> _remote = new(StringComparer.Ordinal);
    private CancellationTokenSource? _lifetime;
    private IMediaPublication? _microphonePublication;
    private CancellationTokenSource? _microphoneCancellation;
    private Task? _microphoneObserver;
    private Task? _pushToTalkSyncTask;
    private string _microphoneDeviceId = "default";
    private bool _publicationAllowed = true;
    private AudioRenderReferencePump? _referencePump;
    private volatile bool _confirmPlaybackReference;
    private Task? _speakingExpiryTask;
    private readonly MicrophonePrivacyState _privacy = new();
    private IPushToTalkLatch? _pushToTalkLatch;
    private long _pushToTalkRevisionFloor = -1;
    private (long Revision, long? Binding)? _lastClickSuppressionPress;
    private int _microphoneBitrateKbps = 64;
    private int _disposed;
    private float _microphoneGain = 1f;
    private float _microphoneLevel;
    private MicrophoneActivationSettings _microphoneActivation = new();
    private int _speechActivationState;
    private AudioProcessingFailure? _speechActivationFailure;
    private readonly Lock _processingBudgetSync = new();
    private readonly AudioProcessingBudget _processingBudget = new();
    private float _screenPlaybackGain = 1f;
    private readonly Dictionary<string, float> _participantGains = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpeakingActivity> _speaking = new(StringComparer.Ordinal);
    private float _comfortNoiseGain;
    private bool _comfortNoiseSessionActive;
    private long _remoteFrames;

    public VoiceMediaCoordinator(IMediaSession session, IMicrophoneCapture microphone,
        IVoiceProcessor processor, IAudioPlaybackMixer playback, bool ownsPlayback = true)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _microphone = microphone ?? throw new ArgumentNullException(nameof(microphone));
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _render = playback as IAudioRenderReferenceSource
                  ?? throw new ArgumentException("Playback must supply the actual APM render reference.",
                      nameof(playback));
        _ownsPlayback = ownsPlayback;
        if (_processor is IVoiceNoiseSuppressionControl control)
            control.NoiseSuppressionChanged += OnNoiseSuppressionChanged;
    }

    public event EventHandler<MediaWorkerFailedEventArgs>? WorkerFailed;
    public event EventHandler<ParticipantSpeakingChangedEventArgs>? SpeakingChanged;
    public event EventHandler? NoiseSuppressionChanged;
    public event EventHandler? SpeechActivationChanged;

    public SpeechActivationState SpeechActivationState =>
        (SpeechActivationState)Volatile.Read(ref _speechActivationState);

    private AudioProcessingFailure? SpeechActivationFailure => Volatile.Read(ref _speechActivationFailure);

    public VoiceNoiseSuppressionState NoiseSuppressionState =>
        (_processor as IVoiceNoiseSuppressionControl)?.NoiseSuppressionState ?? VoiceNoiseSuppressionState.Disabled;

    public void SetDpdfNetEnabled(bool enabled)
    {
        (_processor as IVoiceNoiseSuppressionControl)?.SetDpdfNetEnabled(enabled);
    }

    public void SetDpdfNetAttenuationLimit(double decibels)
    {
        (_processor as IVoiceNoiseSuppressionControl)?.SetDpdfNetAttenuationLimit(decibels);
    }

    public void SetWebRtcSettings(WebRtcProcessingSettings settings)
    {
        (_processor as IVoiceNoiseSuppressionControl)?.SetWebRtcSettings(settings);
    }

    public void SetMicrophoneTestMuted(bool muted)
    {
        ChangePrivacy(MicrophonePrivacyReason.MicrophoneTest, muted);
    }

    /// <summary>Suppresses only room transmission while a separate local voice-message capture is active.</summary>
    public void SetVoiceMessageMuted(bool muted)
    {
        ChangePrivacy(MicrophonePrivacyReason.VoiceMessage, muted);
    }

    /// <summary>Waits for the stable local publication to acknowledge the temporary microphone gate before recording starts.</summary>
    public async Task AcknowledgeVoiceMessageSuppressionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!_privacy.HasReason(MicrophonePrivacyReason.VoiceMessage) || _microphonePublication is null) return;
            if (_microphonePublication is not IMediaPublicationMuteControl muteControl)
                throw new InvalidOperationException("The room adapter cannot acknowledge microphone suspension.");
            await Task.Run(() => muteControl.SetMuted(true), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes capture transmission during room transitions independently of user mute and microphone tests.</summary>
    public void SetTransitionMuted(bool muted)
    {
        if (muted && GetPushToTalkSnapshot() is { } snapshot)
            Interlocked.Exchange(ref _pushToTalkRevisionFloor, snapshot.Revision);
        ChangePrivacy(MicrophonePrivacyReason.RoomTransition, muted);
    }

    public void SetOutputGain(float gain)
    {
        (_playback as IAudioOutputVolumeControl)?.SetOutputGain(gain);
    }

    public void SetComfortNoiseGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(gain));
        lock (_remoteSync)
        {
            _comfortNoiseGain = gain;
            UpdateComfortNoise();
        }
    }

    /// <summary>Silences the background until the next voice start, even if video or transport cleanup blocks.</summary>
    public void StopComfortNoise()
    {
        lock (_remoteSync)
        {
            _comfortNoiseSessionActive = false;
            UpdateComfortNoise();
        }
    }

    private void OnConnectionStateChanged(object? sender, MediaConnectionStateChangedEventArgs args)
    {
        lock (_remoteSync) UpdateComfortNoise();
    }

    // Under _remoteSync. The mixer hears remote tracks, but never our own microphone.
    private void UpdateComfortNoise()
    {
        if (_playback is not IAudioComfortNoiseControl control) return;
        var listening = _comfortNoiseSessionActive && _session.State == MediaConnectionState.Connected &&
                        !_speaking.ContainsKey(string.Empty);
        control.SetComfortNoiseGain(listening ? _comfortNoiseGain : 0);
    }

    private void OnNoiseSuppressionChanged(object? sender, EventArgs args)
    {
        NoiseSuppressionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Indicates ownership of the voice graph, including authorized receive-only sessions.</summary>
    public bool IsStarted => Volatile.Read(ref _lifetime) is not null;

    public bool IsMicrophonePublishing => Volatile.Read(ref _microphonePublication) is not null;

    /// <summary>Indicates that the echo canceller has lost its playback reference reader.</summary>
    public bool HasPlaybackReferenceFailure => _processor.RequiresPlaybackReference &&
                                               (_confirmPlaybackReference || Volatile.Read(ref _referencePump)?.HasFailed == true);

    /// <summary>Remains true until affected subscriptions play audio again or retire.</summary>
    public bool HasRemotePlaybackFailure
    {
        get
        {
            lock (_remoteSync)
                return _remote.Values.Any(worker => worker.Retry is not null && !worker.Cancellation.IsCancellationRequested);
        }
    }

    /// <summary>Allows at most one pending read retry per subscribed audio track on this refresh.</summary>
    public void RetryRemotePlayback()
    {
        lock (_remoteSync)
            foreach (var worker in _remote.Values)
                worker.Retry?.TrySetResult();
    }

    /// <summary>Reports whether the current publication can transmit after every local privacy gate is applied.</summary>
    public bool IsMicrophoneGateOpen => _microphonePublication is not null && !IsMicrophoneGateClosed();

    private int MicrophoneBitrateKbps => Volatile.Read(ref _microphoneBitrateKbps);

    /// <summary>Returns the normalized level of processed microphone audio allowed for transmission.</summary>
    public float MicrophoneLevel => IsMicrophoneGateClosed() || _microphonePublication is null
        ? 0
        : Volatile.Read(ref _microphoneLevel);

    /// <summary>Reads current voice activity, including the short hold through gaps between microphone frames.</summary>
    public bool IsParticipantSpeaking(string identity)
    {
        lock (_remoteSync)
        {
            return _speaking.ContainsKey(identity);
        }
    }

    /// <summary>Reads microphone levels for a participant set with one pass over active audio workers.</summary>
    public IReadOnlyDictionary<string, float> GetParticipantMicrophoneLevels()
    {
        var levels = new Dictionary<string, float>(StringComparer.Ordinal);

        var now = Environment.TickCount64;
        lock (_remoteSync)
        {
            foreach (var worker in _remote.Values) worker.AddMicrophoneLevel(levels, now);
        }

        return levels;
    }

    public long RemoteFrames => Interlocked.Read(ref _remoteFrames);

    /// <summary>Returns bounded remote playback queue counters without changing the playout policy.</summary>
    public IReadOnlyList<MediaQueueDiagnostics> GetQueueDiagnostics()
    {
        return (_playback as IMediaQueueDiagnostics)?.GetQueueDiagnostics() ?? [];
    }

    /// <summary>Reads microphone capture and processing diagnostics from the active voice graph.</summary>
    public AudioPipelineDiagnostics GetAudioPipelineDiagnostics()
    {
        var processing = ReadProcessingDiagnostics();
        return new AudioPipelineDiagnostics((_microphone as IAudioCaptureDiagnostics)?.GetCaptureDiagnostics(),
            processing)
        {
            SpeechActivationState = SpeechActivationState,
            SpeechActivationFailure = SpeechActivationFailure
        };
    }

    private VoiceProcessingDiagnostics? ReadProcessingDiagnostics()
    {
        if ((_processor as IVoiceProcessingDiagnostics)?.GetProcessingDiagnostics() is not { } processing)
            return null;
        lock (_processingBudgetSync)
            return processing with { Total = _processingBudget.GetSnapshot() };
    }

    private void SetSpeechActivationState(SpeechActivationState state)
    {
        if (Interlocked.Exchange(ref _speechActivationState, (int)state) != (int)state)
            SpeechActivationChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task StartAsync(string microphoneDeviceId = "default", string? outputDeviceId = null,
        bool publishMicrophone = true, CancellationToken cancellationToken = default)
        => StartAsync(microphoneDeviceId, outputDeviceId, publishMicrophone, new MediaJoinProgress(), cancellationToken);

    public async Task StartAsync(string microphoneDeviceId, string? outputDeviceId, bool publishMicrophone,
        MediaJoinProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_lifetime is not null) throw new InvalidOperationException("Voice media is already started.");
            if (_session.State != MediaConnectionState.Connected)
                throw new InvalidOperationException("Connect the media room before starting voice.");
            progress.Stage = MediaJoinStage.AudioOutput;
            await _playback.StartAsync(outputDeviceId, cancellationToken).ConfigureAwait(false);
            progress.Stage = MediaJoinStage.Audio;
            var lifetime = new CancellationTokenSource();
            _lifetime = lifetime;
            _publicationAllowed = publishMicrophone;
            _microphoneDeviceId = microphoneDeviceId;
            _session.TrackSubscribed += OnTrackSubscribed;
            _session.TrackUnsubscribed += OnTrackUnsubscribed;
            try
            {
                var renderCancellation = lifetime.Token;
                _referencePump = CreateReferencePump(renderCancellation);
                _speakingExpiryTask = Task.Run(() => ExpireSpeakingActivityAsync(renderCancellation), CancellationToken.None);
                if (Volatile.Read(ref _pushToTalkLatch) is not null)
                    _pushToTalkSyncTask = Task.Run(() => SynchronizePushToTalkLatchAsync(renderCancellation), CancellationToken.None);
                if (_session is IMediaSubscriptionSnapshot snapshot)
                    foreach (var subscription in snapshot.GetActiveSubscriptions())
                        OnTrackSubscribed(_session,
                            new MediaTrackSubscribedEventArgs(subscription.Track, subscription));
                if (publishMicrophone)
                {
                    progress.Stage = MediaJoinStage.Microphone;
                    await StartMicrophoneAsync(microphoneDeviceId, cancellationToken).ConfigureAwait(false);
                }

                _session.StateChanged += OnConnectionStateChanged;
                lock (_remoteSync)
                {
                    _comfortNoiseSessionActive = true;
                    UpdateComfortNoise();
                }
            }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void SetMuted(bool muted)
    {
        ChangePrivacy(MicrophonePrivacyReason.Muted, muted);
        if (muted) ReportSpeaking(string.Empty, false, true);
    }

    public void SetDeafened(bool deafened)
    {
        ChangePrivacy(MicrophonePrivacyReason.Deafened, deafened);
        _playback.SetDeafened(deafened);
        if (deafened) ReportSpeaking(string.Empty, false, true);
    }

    public void SetPushToTalkEnabled(bool enabled)
    {
        if (enabled && GetPushToTalkSnapshot() is { } snapshot)
            Interlocked.Exchange(ref _pushToTalkRevisionFloor, snapshot.Revision);
        lock (_privacySync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _privacy.ConfigurePushToTalk(enabled);
            SynchronizePrivacyBarriers();
        }

        if (enabled) ReportSpeaking(string.Empty, false, true);
    }

    /// <summary>Connects the atomic platform key state to the voice frame gate without invoking media from the input hook.</summary>
    public void SetPushToTalkLatch(IPushToTalkLatch latch)
    {
        ArgumentNullException.ThrowIfNull(latch);
        Volatile.Write(ref _pushToTalkLatch, latch);
        if (_microphone is IMicrophoneCapturePushToTalkLatch captureLatch)
            captureLatch.SetPushToTalkLatch(latch);
        if (_privacy.PushToTalkEnabled)
            Interlocked.Exchange(ref _pushToTalkRevisionFloor, latch.Current.Revision);
    }

    public void SetPushToTalkPressed(bool pressed)
    {
        if (_privacy.PushToTalkEnabled && GetPushToTalkSnapshot() is not null)
            pressed = GetMicrophoneTransmitPermit().IsAllowed;
        ChangePrivacy(MicrophonePrivacyReason.PushToTalkPressed, pressed);
        if (!pressed && _privacy.PushToTalkEnabled) ReportSpeaking(string.Empty, false, true);
    }

    public void SetMicrophoneGain(float gain)
    {
        ValidateGain(gain);
        Volatile.Write(ref _microphoneGain, gain);
    }

    public void SetMicrophoneActivation(MicrophoneActivationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        Volatile.Write(ref _microphoneActivation, settings);
    }

    public void SetParticipantGain(string identity, float gain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        if (!ParticipantPlaybackGain.IsValid(gain)) throw new ArgumentOutOfRangeException(nameof(gain));
        lock (_remoteSync)
        {
            _participantGains[identity] = gain;
            foreach (var item in _remote.Where(item =>
                         item.Value.Identity == identity && item.Value.Source == MediaTrackSource.Microphone))
                _playback.SetTrackGain(item.Key, gain);
        }
    }

    /// <summary>Adjusts only the independently selected demonstration audio, including future subscriptions.</summary>
    public void SetScreenPlaybackGain(float gain)
    {
        ValidateGain(gain);
        lock (_remoteSync)
        {
            _screenPlaybackGain = gain;
            foreach (var item in _remote.Where(item => item.Value.Source == MediaTrackSource.ScreenAudio))
                _playback.SetTrackGain(item.Key, gain);
        }
    }

    public async Task SetPublicationAllowedAsync(bool allowed, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _publicationAllowed = allowed;
            if (_lifetime is null) return;
            if (!allowed) await StopMicrophoneCoreAsync().ConfigureAwait(false);
            else if (_microphonePublication is null)
                await StartMicrophoneAsync(_microphoneDeviceId, cancellationToken).ConfigureAwait(false);
            else if (_referencePump is { HasFailed: true } failed && _processor.RequiresPlaybackReference)
                await RestoreReferencePumpAsync(failed, _lifetime.Token, cancellationToken).ConfigureAwait(false);
            else if (_confirmPlaybackReference && _referencePump is { HasProcessedAudio: true })
                _confirmPlaybackReference = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replaces only the microphone publication when the effective channel quality changes, preserving its mute and push-to-talk gates.</summary>
    public async Task SetMicrophoneBitrateAsync(int bitrateKbps, CancellationToken cancellationToken = default)
    {
        if (bitrateKbps is not (32 or 64 or 96 or 128 or 192 or 256))
            throw new ArgumentOutOfRangeException(nameof(bitrateKbps),
                "Microphone quality must use a supported channel bitrate preset.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_microphoneBitrateKbps == bitrateKbps) return;
            Volatile.Write(ref _microphoneBitrateKbps, bitrateKbps);
            if (_lifetime is null || _microphonePublication is null) return;
            await StopMicrophoneCoreAsync().ConfigureAwait(false);
            if (_publicationAllowed)
                await StartMicrophoneAsync(_microphoneDeviceId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SwitchMicrophoneAsync(string deviceId, bool refreshDefault = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (AudioDeviceIdentity.Matches(_microphoneDeviceId, deviceId) &&
                _microphonePublication is not null &&
                _microphonePublication is not IMediaPublicationStatus { Completion.IsCompleted: true } &&
                !(refreshDefault && deviceId.Equals(MiniAudioMicrophoneCapture.DefaultDeviceId,
                    StringComparison.OrdinalIgnoreCase))) return;

            _microphoneDeviceId = deviceId;
            if (_lifetime is null) return;
            await StopMicrophoneCoreAsync().ConfigureAwait(false);
            if (_publicationAllowed) await StartMicrophoneAsync(deviceId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SwitchOutputDeviceAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!_playback.IsStarted && _lifetime is null) return;
            var referencePump = _referencePump;
            var route = _render.OutputRouteVersion;
            referencePump?.SetOutputSwitchInProgress(true);
            try
            {
                await _render.SwitchOutputDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (_render.OutputRouteVersion != route) _processor.ResetPlaybackReference();
                }
                catch (Exception error)
                {
                    // A DSP reset failure must not roll back the screen-audio guard after the native route changed.
                    Trace.TraceError("Could not reset playback reference after changing output: {0}",
                        error);
                }
                finally
                {
                    referencePump?.SetOutputSwitchInProgress(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task? observer;
        Exception? stopFailure = null;
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            stopFailure = error;
        }
        finally
        {
            observer = _microphoneObserver;
            _gate.Release();
        }

        if (observer is not null)
            try
            {
                await observer.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                stopFailure ??= error;
            }

        if (stopFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopFailure).Throw();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_privacySync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
        }

        List<Exception> failures = [];
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await _microphone.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        if (_ownsPlayback)
            try
            {
                await _playback.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (_processor is IVoiceNoiseSuppressionControl control)
            control.NoiseSuppressionChanged -= OnNoiseSuppressionChanged;
        try
        {
            _processor.Dispose();
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        if (failures.Count != 0)
            throw new AggregateException("Voice cleanup failed after releasing all media owners.", failures);
    }

    private AudioRenderReferencePump CreateReferencePump(CancellationToken lifetime) =>
        new(_render, _processor, error => ReportFailure("render reference", error), lifetime: lifetime);

    // Retry once per refresh while capture is active. The render source has a single reader
    // and the echo canceller must discard samples from before the interruption.
    private async Task RestoreReferencePumpAsync(AudioRenderReferencePump failed, CancellationToken lifetime,
        CancellationToken token)
    {
        await failed.DisposeAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _processor.ResetPlaybackReference();
        var replacement = CreateReferencePump(lifetime);
        try
        {
            replacement.SetMicrophonePrepared(true);
            // A replacement task can fail before it feeds its first frame to the echo canceller.
            _confirmPlaybackReference = true;
            _referencePump = replacement;
        }
        catch
        {
            await replacement.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartMicrophoneAsync(string deviceId, CancellationToken cancellationToken)
    {
        var lifetime = _lifetime ?? throw new InvalidOperationException("Voice media is not started.");
        var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _microphoneCancellation = captureCancellation;
        try
        {
            // Keep AEC warm for the prepared stream regardless of mute/PTT/publication privacy gates.
            _referencePump?.SetMicrophonePrepared(true);
            var format = new MediaAudioFormat(48_000, 1, MicrophoneBitrateKbps);
            var frames = ProcessMicrophoneAsync(deviceId, captureCancellation.Token);
            _microphonePublication = _session is IMediaAudioTransmitPermitSession guardedSession
                ? await guardedSession.PublishAudioWithTransmitPermitAsync(MediaTrackSource.Microphone, "microphone",
                    format, frames, GetMicrophoneTransmitPermit, cancellationToken).ConfigureAwait(false)
                : await _session.PublishAudioAsync(MediaTrackSource.Microphone, "microphone", format, frames,
                    cancellationToken).ConfigureAwait(false);
            await Task.Run(SynchronizePrivacyBarriers, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _referencePump?.SetMicrophonePrepared(false);
            await captureCancellation.CancelAsync();
            captureCancellation.Dispose();
            _microphoneCancellation = null;
            var publication = _microphonePublication;
            _microphonePublication = null;
            if (publication is null) throw;

            try
            {
                await publication.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Debug.WriteLine($"Microphone publication cleanup failed: {error}");
            }

            throw;
        }

        if (_microphonePublication is IMediaPublicationStatus status)
            _microphoneObserver = ObservePublicationAsync(_microphonePublication, status);
    }

    private async Task StopMicrophoneCoreAsync()
    {
        _referencePump?.SetMicrophonePrepared(false);
        var publication = _microphonePublication;
        _microphonePublication = null;
        var cancellation = _microphoneCancellation;
        _microphoneCancellation = null;
        if (cancellation is not null)
            await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            if (publication is not null) await publication.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            cancellation?.Dispose();
            Volatile.Write(ref _microphoneLevel, 0);
            ReportSpeaking(string.Empty, false, true);
        }
    }

    private async Task ObservePublicationAsync(IMediaPublication publication, IMediaPublicationStatus status)
    {
        try
        {
            Exception? failure = null;
            try
            {
                await status.Completion.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }

            failure ??= status.Failure;
            var interrupted = _session.State is MediaConnectionState.Reconnecting or MediaConnectionState.Disconnected;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_microphonePublication, publication)) return;
                try
                {
                    await StopMicrophoneCoreAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure ??= error;
                }
            }
            finally
            {
                _gate.Release();
            }

            // A lost transport ends its linked capture normally. Keep reporting genuine device errors.
            if (interrupted && failure is null) return;
            ReportFailure("microphone publication",
                failure ?? new IOException("Microphone capture ended unexpectedly."));
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Microphone publication observer failed: {error}");
        }
    }

    private async IAsyncEnumerable<AudioFrame> ProcessMicrophoneAsync(string deviceId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var normalizer = new AudioBlockNormalizer();
        var pttRevision = GetPushToTalkSnapshot()?.Revision ?? 0;
        if (_processor is IVoiceNoiseSuppressionControl control) control.ResetMicrophoneStream();
        using var processing = new MicrophoneBlockProcessor(_processor, SetSpeechActivationState);
        if (Volatile.Read(ref _microphoneActivation).SpeechActivationEnabled && !_privacy.PushToTalkEnabled)
            try
            {
                await processing.PrepareAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Preparing the optional detector follows the same normal shutdown contract as capture.
            }

        if (cancellationToken.IsCancellationRequested) yield break;
        Volatile.Write(ref _speechActivationFailure, processing.SpeechActivationFailure);
        SynchronizePrivacyBarriers();
        var privacyEpoch = _privacy.Version;
        await using var capture =
            _microphone.CaptureAsync(deviceId, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool hasFrame;
            try
            {
                hasFrame = await capture.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                hasFrame = false;
            }

            // Local capture has its own cancellation token. End the sequence normally so a
            // publication consumer cannot misclassify its shutdown as a worker failure.
            if (!hasFrame) yield break;
            var input = capture.Current;
            AudioFrame[] blocks;
            try
            {
                var currentPttRevision = GetPushToTalkSnapshot()?.Revision ?? 0;
                if (currentPttRevision != pttRevision)
                {
                    normalizer.Reset();
                    processing.ResetActivation();
                    if (_processor is IVoiceNoiseSuppressionControl resetBinding)
                        resetBinding.ResetMicrophoneStream();
                    pttRevision = currentPttRevision;
                }

                var inputPermit = GetMicrophoneTransmitPermit();
                if ((input.CaptureTransmitPermitRevision is { } capturedRevision &&
                     capturedRevision != inputPermit.Revision) ||
                    (input.CaptureTransmitPermitBindingRevision is { } capturedBinding &&
                     capturedBinding != inputPermit.BindingRevision))
                {
                    input.Samples.Span.Clear();
                    normalizer.Reset();
                    processing.ResetActivation();
                    if (_processor is IVoiceNoiseSuppressionControl resetStaleInput)
                        resetStaleInput.ResetMicrophoneStream();
                    continue;
                }

                // A callback may already have been yielded when mute/PTT changes.
                // Its immutable epoch is checked before any samples enter DSP history.
                if (input.CapturePrivacyEpoch != _privacy.Version)
                {
                    input.Samples.Span.Clear();
                    normalizer.Reset();
                    processing.ResetActivation();
                    if (_processor is IVoiceNoiseSuppressionControl resetStale) resetStale.ResetMicrophoneStream();
                    privacyEpoch = _privacy.Version;
                    continue;
                }

                blocks = normalizer.AppendArray(input);
                if (normalizer.HadDiscontinuity)
                {
                    if (_processor is IVoiceNoiseSuppressionControl reset) reset.ResetMicrophoneStream();
                    processing.ResetActivation(true);
                }
            }
            finally
            {
                input.Dispose();
            }

            var transferred = 0;
            try
            {
                foreach (var block in blocks)
                {
                    var started = Stopwatch.GetTimestamp();
                    var blockPermit = GetMicrophoneTransmitPermit();
                    var currentEpoch = _privacy.Version;
                    if (currentEpoch != privacyEpoch)
                    {
                        // AppendArray already dropped the previous epoch. Keep the partial
                        // next block when it belongs to the newly opened microphone.
                        if (block.CapturePrivacyEpoch != currentEpoch) normalizer.Reset();
                        processing.ResetActivation();
                        if (_processor is IVoiceNoiseSuppressionControl resetPrivacy)
                            resetPrivacy.ResetMicrophoneStream();
                        privacyEpoch = currentEpoch;
                    }

                    if ((block.CaptureTransmitPermitRevision is { } capturedPttRevision &&
                         capturedPttRevision != blockPermit.Revision) ||
                        (block.CaptureTransmitPermitBindingRevision is { } capturedBindingRevision &&
                         capturedBindingRevision != blockPermit.BindingRevision))
                    {
                        block.Samples.Span.Clear();
                        block.Dispose();
                        processing.ResetActivation();
                        if (_processor is IVoiceNoiseSuppressionControl resetStaleBlock)
                            resetStaleBlock.ResetMicrophoneStream();
                        transferred++;
                        continue;
                    }

                    // One native callback can produce several blocks. A later block
                    // must not survive a privacy transition while an earlier one yielded.
                    if (block.CapturePrivacyEpoch != currentEpoch)
                    {
                        block.Samples.Span.Clear();
                        block.Dispose();
                        transferred++;
                        continue;
                    }

                    var settings = Volatile.Read(ref _microphoneActivation);
                    var pushToTalk = _privacy.PushToTalkEnabled;
                    if (settings.SpeechActivationEnabled && pushToTalk)
                        settings = settings with { SpeechActivationEnabled = false };
                    var newPress = pushToTalk && blockPermit.IsAllowed &&
                                   IsNewPushToTalkPress(blockPermit, block.CapturePrivacyEpoch);
                    var activationRms = processing.ProcessMicrophone(block, settings, newPress);
                    var gated = IsMicrophoneGateClosed();
                    processing.ApplyActivation(block, Volatile.Read(ref _microphoneGain), settings, activationRms,
                        gated);
                    Volatile.Write(ref _speechActivationFailure, processing.SpeechActivationFailure);
                    gated = IsMicrophoneGateClosed();
                    if (gated)
                    {
                        block.Samples.Span.Clear();
                        processing.SuppressActivation();
                    }

                    if (_privacy.Version != privacyEpoch)
                    {
                        block.Samples.Span.Clear();
                        processing.ResetActivation();
                    }

                    var rms = MeasureRms(block);
                    var finalPermit = GetMicrophoneTransmitPermit();
                    if (finalPermit.Revision != blockPermit.Revision ||
                        finalPermit.BindingRevision != blockPermit.BindingRevision)
                    {
                        block.Samples.Span.Clear();
                        processing.ResetActivation();
                        block.Dispose();
                        transferred++;
                        continue;
                    }

                    block.TransmitPermitRevision = blockPermit.Revision;
                    block.TransmitPermitBindingRevision = blockPermit.BindingRevision;
                    Volatile.Write(ref _microphoneLevel, NormalizeVoiceLevel(rms));
                    ReportSpeaking(string.Empty, rms > 0.01);
                    lock (_processingBudgetSync)
                    {
                        _processingBudget.Observe(started);
                    }

                    transferred++;
                    yield return block;
                }
            }
            finally
            {
                for (var i = transferred; i < blocks.Length; i++) blocks[i].Dispose();
            }
        }
    }

    private async Task ExpireSpeakingActivityAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                string[] identities;
                lock (_remoteSync)
                {
                    identities = [.. _speaking.Keys];
                }

                foreach (var identity in identities) ReportSpeaking(identity, false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void OnTrackSubscribed(object? sender, MediaTrackSubscribedEventArgs args)
    {
        if (args.Track.Kind != MediaTrackKind.Audio) return;
        CancellationTokenSource? previousCancellation = null;
        lock (_remoteSync)
        {
            if (_lifetime is null || _lifetime.IsCancellationRequested) return;
            var previous = Task.CompletedTask;
            if (_remote.TryGetValue(args.Track.TrackId, out var existing))
            {
                if (ReferenceEquals(existing.Subscription, args.Subscription) &&
                    !existing.Cancellation.IsCancellationRequested) return;
                previous = existing.Task;
                previousCancellation = existing.Cancellation;
            }

            var worker = new RemotePlayback(CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token),
                args.Subscription, args.Track.ParticipantIdentity, args.Track.Source);
            _remote[args.Track.TrackId] = worker;
            // Queued frames may be read synchronously. Start outside this lock so
            // speaking callbacks never inherit the subscription registration lock.
            worker.Task = Task.Run(() => RunRemoteAsync(args.Subscription, worker, previous), CancellationToken.None);
        }

        CancelRemote(previousCancellation);
    }

    private void OnTrackUnsubscribed(object? sender, MediaTrackUnsubscribedEventArgs args)
    {
        CancellationTokenSource? cancellation;
        lock (_remoteSync)
        {
            cancellation = _remote.TryGetValue(args.Track.TrackId, out var worker) &&
                           ReferenceEquals(worker.Subscription, args.Subscription)
                ? worker.Cancellation
                : null;
        }

        CancelRemote(cancellation);
    }

    private static void CancelRemote(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker can finish after the lookup and already release its source.
        }
    }

    private async Task RunRemoteAsync(IMediaSubscription subscription, RemotePlayback worker, Task previous)
    {
        var cancellationToken = worker.Cancellation.Token;
        try
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Debug.WriteLine($"Previous remote audio worker failed: {error}");
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await PlayRemoteAsync(subscription, worker, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception error)
                {
                    // A retired Pion decoder can stop just before its unsubscribe callback arrives.
                    if (cancellationToken.IsCancellationRequested ||
                        _session is IMediaSubscriptionSnapshot snapshot &&
                        !snapshot.GetActiveSubscriptions().Any(active => ReferenceEquals(active, subscription)))
                        break;

                    var firstFailure = worker.Retry is null;
                    var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    worker.Retry = retry;
                    if (firstFailure) ReportFailure($"remote audio {subscription.Track.TrackId}", error);
                    // Never spin on a broken decoder. A refresh signals only the current owner.
                    await retry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                await _playback.StopTrackAsync(subscription.Track.TrackId).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                ReportFailure($"remote audio cleanup {subscription.Track.TrackId}", error);
            }
            finally
            {
                lock (_remoteSync)
                {
                    if (_remote.TryGetValue(subscription.Track.TrackId, out var current) &&
                        ReferenceEquals(current, worker))
                        _remote.Remove(subscription.Track.TrackId);
                }

                worker.Cancellation.Dispose();
            }

            if (subscription.Track.Source == MediaTrackSource.Microphone)
                ReportSpeaking(worker.Identity, false, true, true);
        }
    }

    private async Task PlayRemoteAsync(IMediaSubscription subscription, RemotePlayback worker,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_remoteSync)
        {
            // The previous worker removes this SID's mixer state during cleanup.
            // Restore the current gain only after that cleanup has completed.
            switch (worker.Source)
            {
                case MediaTrackSource.Microphone when _participantGains.TryGetValue(worker.Identity, out var gain):
                    _playback.SetTrackGain(subscription.Track.TrackId, gain);
                    break;
                case MediaTrackSource.ScreenAudio:
                    _playback.SetTrackGain(subscription.Track.TrackId, _screenPlaybackGain);
                    break;
            }
        }

        await foreach (var frame in subscription.ReadAudioAsync(cancellationToken).ConfigureAwait(false))
        {
            // The mixer consumes each decoded frame and disposes it, including rejection.
            if (subscription.Track.Source == MediaTrackSource.Microphone)
            {
                var rms = MeasureRms(frame);
                Volatile.Write(ref worker.Level, NormalizeVoiceLevel(rms));
                Interlocked.Exchange(ref worker.LevelUpdatedAt, Environment.TickCount64);
                ReportSpeaking(worker.Identity, rms > 0.01);
            }

            await _playback.SubmitAsync(subscription.Track.TrackId, frame, cancellationToken).ConfigureAwait(false);
            if (worker.Retry is not null) worker.Retry = null;
            Interlocked.Increment(ref _remoteFrames);
        }
    }

    private async Task StopCoreAsync()
    {
        var lifetime = _lifetime;
        if (lifetime is null) return;
        _session.StateChanged -= OnConnectionStateChanged;
        StopComfortNoise();
        _session.TrackSubscribed -= OnTrackSubscribed;
        _session.TrackUnsubscribed -= OnTrackUnsubscribed;
        await lifetime.CancelAsync();
        Exception? publicationFailure = null;
        try
        {
            await StopMicrophoneCoreAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            publicationFailure = error;
        }

        RemotePlayback[] workers;
        lock (_remoteSync)
        {
            workers = [.. _remote.Values];
            _remote.Clear();
            _lifetime = null;
        }

        var reference = _referencePump;
        _referencePump = null;
        _confirmPlaybackReference = false;
        try
        {
            await Task.WhenAll(workers.Select(worker => worker.Task)
                .Append(reference?.DisposeAsync().AsTask() ?? Task.CompletedTask)
                .Append(_pushToTalkSyncTask ?? Task.CompletedTask)
                .Append(_speakingExpiryTask ?? Task.CompletedTask)).ConfigureAwait(false);
        }
        finally
        {
            _speakingExpiryTask = null;
            _pushToTalkSyncTask = null;
            lifetime.Dispose();
            lock (_remoteSync)
            {
                _speaking.Clear();
            }
        }

        if (publicationFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
    }

    private void ReportFailure(string operation, Exception error)
    {
        WorkerFailed?.Invoke(this, new MediaWorkerFailedEventArgs(operation, error));
    }

    // The capture worker records a hold once, even if a device or bitrate change restarts capture.
    private bool IsNewPushToTalkPress(MediaAudioTransmitPermit permit, long captureEpoch)
    {
        if (_privacy.GetPushToTalkPressVersion(captureEpoch) is not { } pressVersion) return false;
        var press = Volatile.Read(ref _pushToTalkLatch) is null
            ? (pressVersion, (long?)null)
            : (permit.Revision, permit.BindingRevision);
        if (_lastClickSuppressionPress == press) return false;
        _lastClickSuppressionPress = press;
        return true;
    }

    private bool IsMicrophoneGateClosed()
    {
        return _privacy.IsClosedExceptPushToTalk || !GetMicrophoneTransmitPermit().IsAllowed;
    }

    private MediaAudioTransmitPermit GetMicrophoneTransmitPermit()
    {
        var snapshot = GetPushToTalkSnapshot();
        if (!_privacy.PushToTalkEnabled)
            return new MediaAudioTransmitPermit(snapshot?.Revision ?? 0, snapshot?.BindingRevision ?? 0, true);

        if (snapshot is not { } observed)
            return new MediaAudioTransmitPermit(_privacy.Version, 0,
                _privacy.HasReason(MicrophonePrivacyReason.PushToTalkPressed));

        if (observed is { IsEnabled: true, IsPressed: true, Failure: null } &&
            observed.Revision > Interlocked.Read(ref _pushToTalkRevisionFloor))
            return new MediaAudioTransmitPermit(observed.Revision, observed.BindingRevision, true);

        return new MediaAudioTransmitPermit(observed.Revision, observed.BindingRevision, false);
    }

    private PushToTalkLatchSnapshot? GetPushToTalkSnapshot()
    {
        return Volatile.Read(ref _pushToTalkLatch)?.Current;
    }

    private async Task SynchronizePushToTalkLatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var pressed = _privacy.PushToTalkEnabled && GetMicrophoneTransmitPermit().IsAllowed;
                if (_privacy.HasReason(MicrophonePrivacyReason.PushToTalkPressed) != pressed)
                    SetPushToTalkPressed(pressed);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            ReportFailure("push-to-talk latch", error);
        }
    }

    private void ChangePrivacy(MicrophonePrivacyReason reason, bool enabled)
    {
        lock (_privacySync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _privacy.Change(reason, enabled);
            SynchronizePrivacyBarriers();
        }
    }

    private void SynchronizePrivacyBarriers()
    {
        lock (_privacySync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var closed = _privacy.IsClosed;
            _microphone.SetPrivacyEpoch(_privacy.Version, closed);
            if (_microphonePublication is IMediaPublicationMuteControl muteControl) muteControl.SetMuted(closed);
        }
    }

    private static void ValidateGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0f or > 2f) throw new ArgumentOutOfRangeException(nameof(gain));
    }

    private static double MeasureRms(AudioFrame frame)
    {
        double energy = 0;
        foreach (var sample in frame.Samples.Span) energy += sample * sample;
        return frame.Samples.Length > 0 ? Math.Sqrt(energy / frame.Samples.Length) : 0;
    }

    private static float NormalizeVoiceLevel(double rms)
    {
        return rms > 0.01
            ? 0.55f + 0.45f * (float)Math.Clamp((20 * Math.Log10(rms) + 40) / 22, 0, 1)
            : 0;
    }

    private void ReportSpeaking(string identity, bool active, bool force = false,
        bool requireNoRemoteMicrophone = false)
    {
        bool changed;
        lock (_remoteSync)
        {
            // A retiring subscription must not clear a replacement microphone's indicator.
            if (requireNoRemoteMicrophone && _remote.Values.Any(worker =>
                    worker.Identity == identity && worker is
                    { Source: MediaTrackSource.Microphone, Cancellation.IsCancellationRequested: false }))
                return;

            var wasSpeaking = _speaking.TryGetValue(identity, out var activity);
            var now = Environment.TickCount64;
            var speaking = active || (!force && activity is not null && now - activity.LastSpeech < 350);
            if (speaking)
            {
                if (activity is null) _speaking[identity] = new SpeakingActivity { LastSpeech = now };
                else if (active) activity.LastSpeech = now;
            }
            else
            {
                _speaking.Remove(identity);
            }

            changed = wasSpeaking != speaking;
            active = speaking;
            if (changed && identity.Length == 0) UpdateComfortNoise();
        }

        if (changed) SpeakingChanged?.Invoke(this, new ParticipantSpeakingChangedEventArgs(identity, active));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>Tracks cancellation and completion of a decoded remote audio worker.</summary>
    private sealed class RemotePlayback(
        CancellationTokenSource cancellation,
        IMediaSubscription subscription,
        string identity,
        MediaTrackSource? source)
    {
        public float Level;
        public long LevelUpdatedAt;
        public volatile TaskCompletionSource? Retry;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public IMediaSubscription Subscription { get; } = subscription;
        public string Identity { get; } = identity;
        public MediaTrackSource? Source { get; } = source;
        public Task Task { get; set; } = Task.CompletedTask;

        public void AddMicrophoneLevel(Dictionary<string, float> levels, long now)
        {
            if (Source != MediaTrackSource.Microphone || Cancellation.IsCancellationRequested ||
                now - Interlocked.Read(ref LevelUpdatedAt) >= 150) return;

            levels[Identity] = Math.Max(levels.GetValueOrDefault(Identity), Volatile.Read(ref Level));
        }
    }

    /// <summary>Holds voice activity through short pauses without emitting per-frame UI updates.</summary>
    private sealed class SpeakingActivity
    {
        public long LastSpeech { get; set; }
    }
}

/// <summary>Describes a remote participant's transition between speaking and silent states.</summary>
public sealed class ParticipantSpeakingChangedEventArgs(string participantIdentity, bool isSpeaking) : EventArgs
{
    public string ParticipantIdentity { get; } = participantIdentity;
    public bool IsSpeaking { get; } = isSpeaking;
}

/// <summary>Reports an exception raised by a background media worker and the operation it was performing.</summary>
public sealed class MediaWorkerFailedEventArgs(string operation, Exception error) : EventArgs
{
    public string Operation { get; } = operation;
    public Exception Error { get; } = error;
}
