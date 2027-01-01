using System.Diagnostics;
using System.Runtime.CompilerServices;
using Rokat.Media.Audio;
using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;
using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Coordinates explicitly enabled camera, screen and independent screen audio within the existing media room.</summary>
public sealed class VideoMediaCoordinator : IAsyncDisposable, IMediaQueueDiagnostics
{
    private readonly IMediaVideoSession _session;
    private readonly ICameraCapture _camera;
    private readonly IScreenCapture _screen;
    private readonly IScreenAudioCapture _audio;
    private readonly Func<string, IVideoFramePresenter> _presenterFactory;
    private readonly Func<bool>? _useCpuScreenProcessing;
    private readonly VoiceMediaCoordinator _voice;
    private readonly IMediaRemoteTrackEvents? _trackEvents;
    private readonly LocalVideoPublicationPipeline _localVideo;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly Lock _remoteSync = new();
    private readonly Dictionary<string, RemoteVideo> _remote = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IVideoFramePresenter> _presenters = new(StringComparer.Ordinal);
    private readonly Lock _catalogSync = new();

    private HashSet<string> _permissions = new(StringComparer.Ordinal);
    private IReadOnlyList<MediaRemoteTrack> _remoteTracks = [];
    private CancellationTokenSource? _roomLife;
    private CancellationTokenSource? _previewLife;
    private Task? _catalogTask;
    private Task? _thumbnailTask;
    private long _catalogEventRevision;
    private SourcePublication? _cameraPublication;
    private SourcePublication? _screenPublication;
    private int _cameraPreparationEnabled = 1;
    private int _screenPreparationEnabled = 1;
    private SourcePublication? _audioPublication;
    private string? _cameraSource;
    private ScreenRequest? _screenRequest;
    private string? _audioSource;
    private string? _outputId;
    private volatile bool _catalogVisible;
    private volatile HashSet<string>? _visibleThumbnailTracks;
    private bool _voiceRoomPreviewsVisible;
    private readonly Dictionary<string, DateTimeOffset> _thumbnailTimes = new(StringComparer.Ordinal);
    private ThumbnailCapture? _thumbnailCapture;
    private bool _audioEnabled;
    private int _videoReceptionEnabled = 1;
    private MediaVideoDisplaySize? _videoDisplaySize;
    private int _audioMuted;
    private int _transportInterrupted;
    private int _viewerTransportInterrupted;
    private bool _recoveringVideoSelection;
    private float _audioGain = 1f;
    private int _disposed;

    public VideoMediaCoordinator(IMediaVideoSession session, ICameraCapture camera, IScreenCapture screen,
        IScreenAudioCapture audio, Func<string, IVideoFramePresenter> presenterFactory, VoiceMediaCoordinator voice,
        Func<bool>? useCpuScreenProcessing = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _screen = screen ?? throw new ArgumentNullException(nameof(screen));
        _audio = audio ?? throw new ArgumentNullException(nameof(audio));
        _presenterFactory = presenterFactory ?? throw new ArgumentNullException(nameof(presenterFactory));
        _voice = voice ?? throw new ArgumentNullException(nameof(voice));
        _useCpuScreenProcessing = useCpuScreenProcessing;
        _trackEvents = session as IMediaRemoteTrackEvents;
        _localVideo = new LocalVideoPublicationPipeline(PresentLocalAsync,
            sink => sink == "local-camera" ? Volatile.Read(ref _cameraPreparationEnabled) != 0 :
                sink != "local-screen" || Volatile.Read(ref _screenPreparationEnabled) != 0);
    }

    public event Action? Changed;
    public bool IsCameraPublishing => _cameraPublication is not null;
    public bool IsScreenPublishing => _screenPublication is not null;

    /// <summary>Manual quality retained through an interruption, independently of short-lived server grants.</summary>
    public ScreenShareQualityDto? RequestedScreenQuality =>
        Volatile.Read(ref _screenRequest)?.Quality;

    public bool UseCpuScreenProcessing => _useCpuScreenProcessing?.Invoke() ?? false;
    public bool IsScreenAudioPublishing => _audioPublication is not null;
    public string? CameraSourceId => IsCameraPublishing ? _cameraSource : null;
    public string? ScreenSourceId => IsScreenPublishing ? _screenRequest?.Source : null;
    public string? ScreenAudioSourceId => IsScreenAudioPublishing ? _audioSource : null;
    public bool CanPublishCamera => _permissions.Contains("camera");
    public bool CanPublishScreen => _permissions.Contains("screen_share");
    public bool CanPublishScreenAudio => _permissions.Contains("screen_share_audio");
    public IReadOnlyList<MediaRemoteTrack> RemoteTracks => Volatile.Read(ref _remoteTracks);

    public IReadOnlyList<MediaRemoteTrack> RemoteStreams => (MediaRemoteTrack[])[.. RemoteTracks
        .Where(track => track.Source is MediaTrackSource.Camera or MediaTrackSource.Screen)];

    public string? SelectedVideoTrackId => SelectedVideoTarget?.FindTrackId(RemoteTracks);

    public string? SelectedScreenIdentity => SelectedVideoTarget is { Source: MediaTrackSource.Screen } selected
        ? selected.ParticipantIdentity
        : null;

    public MediaVideoTarget? SelectedVideoTarget { get; private set; }
    public string? ErrorCode { get; private set; }

    public async Task<VideoSources> GetSourcesAsync(string? screenSourceId = null,
        IReadOnlyList<CaptureSource>? knownCameras = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var cameras = knownCameras is null
            ? _camera.GetSourcesAsync(cancellationToken)
            : Task.FromResult(knownCameras);
        var screens = _screen.GetSourcesAsync(cancellationToken);
        var audio = GetScreenAudioSourcesAsync(screenSourceId, cancellationToken);
        await Task.WhenAll(cameras, screens, audio).ConfigureAwait(false);
        return new VideoSources(cameras.Result, screens.Result, audio.Result);
    }

    public Task<IReadOnlyList<CaptureSource>> GetScreenAudioSourcesAsync(string? screenSourceId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _audio.GetSourcesForScreenAsync(screenSourceId, _outputId, cancellationToken);
    }

    /// <summary>Starts room consumers and restores only manual source intent retained by same-room reauthorization.</summary>
    public Task StartAsync(IReadOnlyList<string> publishSources, string? conversationOutputId,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            if (_roomLife is not null) throw new InvalidOperationException("Video media is already started.");
            if (_session.State != MediaConnectionState.Connected)
                throw new InvalidOperationException("Connect the media room before starting video.");
            _permissions = publishSources.ToHashSet(StringComparer.Ordinal);
            _outputId = conversationOutputId;
            ClearDeniedIntent(_permissions);
            _roomLife = new CancellationTokenSource();
            lock (_catalogSync) _catalogEventRevision = 0;
            Volatile.Write(ref _transportInterrupted, 0);
            lock (_remoteSync)
                UpdateLocalPreviewLifetimeCore();
            _session.TrackSubscribed += OnTrackSubscribed;
            _session.TrackUnsubscribed += OnTrackUnsubscribed;
            _session.StateChanged += OnMediaStateChanged;
            if (_trackEvents is not null) _trackEvents.RemoteTracksChanged += OnRemoteTracksChanged;
            await _session.SetVideoDisplaySizeAsync(_videoDisplaySize, cancellationToken).ConfigureAwait(false);
            await _session
                .SetVideoReceptionEnabledAsync(Volatile.Read(ref _videoReceptionEnabled) != 0, cancellationToken)
                .ConfigureAwait(false);
            await _session.SelectVideoAsync(SelectedVideoTarget, cancellationToken).ConfigureAwait(false);
            await RefreshCatalogCoreAsync(cancellationToken).ConfigureAwait(false);

            AttachSnapshot();
            var roomToken = _roomLife.Token;
            _catalogTask = RunCatalogAsync(roomToken);
            await RestoreAllowedSourcesAsync(cancellationToken).ConfigureAwait(false);
            PublishChanged();
        }, cancellationToken);
    }

    public Task UpdatePermissionsAsync(IReadOnlyList<string> publishSources,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            _permissions = publishSources.ToHashSet(StringComparer.Ordinal);
            ClearDeniedIntent(_permissions);
            try
            {
                await StopSourcesCoreAsync(!CanPublishCamera, !CanPublishScreen,
                    !CanPublishScreen || !CanPublishScreenAudio).ConfigureAwait(false);
                // A native reconnect may finish before the global owner reads status. Resume only
                // existing manual intent after that owner supplies fresh, permission-checked grants.
                if (_roomLife is not null && _session.State == MediaConnectionState.Connected &&
                    (Interlocked.Exchange(ref _transportInterrupted, 0) != 0 || _screenRequest?.RetryPending == true))
                {
                    try
                    {
                        await RestoreInterruptedSourcesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        Volatile.Write(ref _transportInterrupted, 1);
                        throw;
                    }
                }
            }
            finally
            {
                PublishChanged();
            }
        }, cancellationToken);
    }

    public Task StartCameraAsync(string cameraSourceId, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            async () =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(cameraSourceId);
                RequireRoom();
                RequirePermission(CanPublishCamera);
                await StopCameraCoreAsync().ConfigureAwait(false);
                _cameraSource = cameraSourceId;
                try
                {
                    await StartCameraCoreAsync(cameraSourceId, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    ErrorCode = null;
                }
                catch (Exception error)
                {
                    _cameraSource = null;
                    if (_cameraPublication is not null) await StopCameraCoreAsync().ConfigureAwait(false);
                    ErrorCode = error is OperationCanceledException ? null : "CameraUnavailable";
                    PublishChanged();
                    throw;
                }

                PublishChanged();
            }, cancellationToken);
    }

    public Task StopCameraAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            _cameraSource = null;
            await StopCameraCoreAsync().ConfigureAwait(false);
            PublishChanged();
        }, cancellationToken);
    }

    public Task StartScreenAsync(string screenSourceId, string? audioSourceId = null,
        CancellationToken cancellationToken = default)
    {
        return StartScreenAsync(screenSourceId, audioSourceId, new ScreenShareQualityDto(1920, 1080, 30, 6_000),
            cancellationToken: cancellationToken);
    }

    public Task StartScreenAsync(string screenSourceId, string? audioSourceId, ScreenShareQualityDto quality,
        MediaVideoCodec codec = MediaVideoCodec.Av1, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            async () =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(screenSourceId);
                RequireRoom();
                RequirePermission(CanPublishScreen);
                ArgumentNullException.ThrowIfNull(quality);
                var profile = new MediaVideoFormat(quality.Width, quality.Height, quality.FramesPerSecond,
                    quality.BitrateKbps, codec)
                {
                    UseCpuScreenProcessing = UseCpuScreenProcessing
                };
                await ConfigureScreenAsync(screenSourceId, profile, cancellationToken).ConfigureAwait(false);
                await StopScreenCoreAsync().ConfigureAwait(false);
                _screenRequest = new ScreenRequest(screenSourceId, profile, quality);
                _audioSource = null;
                _audioEnabled = false;
                try
                {
                    await StartScreenCoreAsync(screenSourceId, profile, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    ErrorCode = null;
                    if (audioSourceId is not null)
                    {
                        await TryStartScreenAudioAsync(audioSourceId, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                catch (Exception error)
                {
                    _screenRequest = null;
                    _audioSource = null;
                    _audioEnabled = false;
                    if (_screenPublication is not null) await StopScreenCoreAsync().ConfigureAwait(false);
                    ErrorCode = error is OperationCanceledException ? null : "ScreenUnavailable";
                    PublishChanged();
                    throw;
                }

                PublishChanged();
            }, cancellationToken);
    }

    /// <summary>Keeps the screen running when only its optional audio source is unavailable.</summary>
    private async Task TryStartScreenAudioAsync(string source, CancellationToken cancellationToken)
    {
        try
        {
            RequirePermission(CanPublishScreenAudio);
            await StartAudioCoreAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _audioEnabled = false;
            ErrorCode = error is UnauthorizedAccessException ? "Forbidden" : "ScreenAudioUnavailable";
            if (error is not UnauthorizedAccessException)
                ClientFailureDiagnostics.Record(error, "Media.ScreenAudioRoute",
                    stage: "StartWithScreen", failureCode: ErrorCode);
        }
    }

    /// <summary>Interrupts restoration of this screen while its stop command waits for the media owner.</summary>
    public ScreenRecoverySuspension SuspendScreenRecovery() => new(this);

    public async Task StopScreenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = SuspendScreenRecovery();
        await RunAsync(async () =>
        {
            _screenRequest = null;
            _audioSource = null;
            _audioEnabled = false;
            await StopScreenCoreAsync().ConfigureAwait(false);
            PublishChanged();
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task StartScreenAudioAsync(string audioSourceId, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            async () =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(audioSourceId);
                RequireRoom();
                RequirePermission(CanPublishScreenAudio);
                if (_screenPublication is null) throw new InvalidOperationException("Start a screen before its audio.");
                await StopAudioCoreAsync().ConfigureAwait(false);
                _audioEnabled = false;
                try
                {
                    await StartAudioCoreAsync(audioSourceId, cancellationToken).ConfigureAwait(false);
                    ErrorCode = null;
                }
                catch
                {
                    ErrorCode = "ScreenAudioUnavailable";
                    PublishChanged();
                    throw;
                }

                PublishChanged();
            }, cancellationToken);
    }

    public Task SetScreenAudioEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            async () =>
            {
                if (!enabled)
                {
                    _audioEnabled = false;
                    await StopAudioCoreAsync().ConfigureAwait(false);
                }
                else
                {
                    RequireRoom();
                    RequirePermission(CanPublishScreenAudio);
                    if (_screenPublication is null || _audioSource is null)
                        throw new InvalidOperationException("Choose a screen audio source first.");
                    if (_audioPublication is null)
                        try
                        {
                            await StartAudioCoreAsync(_audioSource, cancellationToken).ConfigureAwait(false);
                            ErrorCode = null;
                        }
                        catch
                        {
                            _audioEnabled = false;
                            ErrorCode = "ScreenAudioUnavailable";
                            PublishChanged();
                            throw;
                        }
                }

                PublishChanged();
            }, cancellationToken);
    }

    /// <summary>Checks the proposed output before the conversation mixer is switched, stopping unsafe sound only.</summary>
    public Task UpdateConversationOutputAsync(string? conversationOutputId,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            _outputId = conversationOutputId;
            if (_audioPublication is not null && _audioSource is not null)
                try
                {
                    await _audio.ValidateRouteAsync(_audioSource, conversationOutputId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _audioEnabled = false;
                    await StopAudioCoreAsync().ConfigureAwait(false);
                    ErrorCode = "ScreenAudioRouteUnsafe";
                    ClientFailureDiagnostics.Record(error, "Media.ScreenAudioRoute",
                        stage: "ConversationOutputChanged", failureCode: "ScreenAudioRouteUnsafe");
                    PublishChanged();
                }
        }, cancellationToken);
    }

    public Task SelectScreenAsync(string? participantIdentity, CancellationToken cancellationToken = default)
    {
        if (participantIdentity is not null) ArgumentException.ThrowIfNullOrWhiteSpace(participantIdentity);
        CancelThumbnail();
        return RunAsync(
            () =>
            {
                _recoveringVideoSelection = false;
                Volatile.Write(ref _viewerTransportInterrupted, 0);
                return SelectVideoCoreAsync(
                    participantIdentity is null
                        ? null
                        : new MediaVideoTarget(participantIdentity, MediaTrackSource.Screen),
                    cancellationToken);
            }, cancellationToken);
    }

    public Task SelectVideoStreamAsync(string? trackId, CancellationToken cancellationToken = default)
    {
        CancelThumbnail();
        return RunAsync(async () =>
        {
            _recoveringVideoSelection = false;
            Volatile.Write(ref _viewerTransportInterrupted, 0);
            MediaVideoTarget? target = null;
            if (trackId is not null)
            {
                var track = RemoteStreams.FirstOrDefault(item => item.TrackId == trackId)
                            ?? throw new KeyNotFoundException("The video source is no longer published.");
                target = new MediaVideoTarget(track.ParticipantIdentity,
                    track.Source ?? throw new InvalidOperationException("The selected video track has no media source."),
                    track.Source == MediaTrackSource.Screen ? track.TrackId : null);
            }

            await SelectVideoCoreAsync(target, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Clears a rejected target only while it still owns the selection.</summary>
    public Task ClearVideoSelectionAsync(MediaVideoTarget expected, CancellationToken cancellationToken = default)
    {
        return RunAsync(() => SelectedVideoTarget == expected
            ? SelectVideoCoreAsync(null, cancellationToken)
            : Task.CompletedTask, cancellationToken);
    }

    private async Task SelectVideoCoreAsync(MediaVideoTarget? target, CancellationToken cancellationToken)
    {
        if (target is not null) RequireRoom();
        var previous = SelectedVideoTarget;
        await StopThumbnailCoreAsync(selectingVideo: true).ConfigureAwait(false);
        try
        {
            await StopRemoteAsync().ConfigureAwait(false);
            SelectedVideoTarget = target;
            if (target is null)
            {
                Volatile.Write(ref _viewerTransportInterrupted, 0);
                _recoveringVideoSelection = false;
            }

            if (_roomLife is not null)
                await _session.SelectVideoAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A cancelled wait for the session gate may have left the thumbnail subscribed.
            // Reapplying the previous selection clears it, including when that selection was null.
            SelectedVideoTarget = previous;
            if (_roomLife is { } room)
            {
                try { await _session.SelectVideoAsync(previous, room.Token).ConfigureAwait(false); }
                catch (Exception) { SelectedVideoTarget = _session.SelectedVideoTarget; }
            }
            throw;
        }
        finally
        {
            AttachSnapshot();
            PublishChanged();
        }
    }

    public Task SetVisibleThumbnailTracksAsync(string[] tracks, CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            _visibleThumbnailTracks = tracks.ToHashSet(StringComparer.Ordinal);
            _catalogVisible = tracks.Length != 0;
            await StopHiddenThumbnailAsync().ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task SetVideoCatalogVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            _visibleThumbnailTracks = null;
            _catalogVisible = visible;
            await StopHiddenThumbnailAsync().ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Enables small screen-share snapshots for participants shown in the active voice room.</summary>
    public Task SetVoiceRoomPreviewsVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            if (_voiceRoomPreviewsVisible == visible) return;
            lock (_remoteSync)
            {
                Volatile.Write(ref _voiceRoomPreviewsVisible, visible);
                UpdateLocalPreviewLifetimeCore();
            }
            _thumbnailTimes.Clear();
            await StopHiddenThumbnailAsync().ConfigureAwait(false);
            if (!visible && Volatile.Read(ref _videoReceptionEnabled) == 0)
                await ClearPresentersAsync().ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task ClearThumbnailCacheAsync(CancellationToken cancellationToken = default)
    {
        CancelThumbnail();
        return RunAsync(async () =>
        {
            await StopThumbnailCoreAsync().ConfigureAwait(false);
            IVideoFramePresenter[] presenters;
            lock (_remoteSync)
            {
                var ids = _presenters.Keys.Where(id => id.StartsWith("snapshot:", StringComparison.Ordinal)).ToArray();
                presenters = [.. ids.Select(id => _presenters[id])];
                foreach (var id in ids) _presenters.Remove(id);
            }

            foreach (var presenter in presenters) await presenter.DisposeAsync().ConfigureAwait(false);
            _thumbnailTimes.Clear();
        }, cancellationToken);
    }

    private void CancelThumbnail()
    {
        lock (_remoteSync)
        {
            _thumbnailCapture?.Cancellation.Cancel();
        }
    }

    public Task SetVideoReceptionEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled && !Volatile.Read(ref _voiceRoomPreviewsVisible)) CancelThumbnail();
        return RunAsync(async () =>
        {
            if (!enabled && !_voiceRoomPreviewsVisible ||
                enabled && _thumbnailCapture is { } sampling && RemoteStreams.Any(track =>
                    track.TrackId == sampling.TrackId && VideoThumbnailPolicy.IsSelectedPublisher(track, SelectedVideoTarget)))
                await StopThumbnailCoreAsync().ConfigureAwait(false);
            lock (_remoteSync)
            {
                var viewerWasEnabled = Volatile.Read(ref _videoReceptionEnabled) != 0;
                Volatile.Write(ref _videoReceptionEnabled, enabled ? 1 : 0);
                UpdateLocalPreviewLifetimeCore(renew: viewerWasEnabled && !enabled);
            }

            Exception? policyError = null;
            if (_roomLife is not null)
                try
                {
                    await _session.SetVideoReceptionEnabledAsync(enabled, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    policyError = error;
                }

            if (!enabled)
            {
                await StopRemoteAsync().ConfigureAwait(false);
                await ClearPresentersAsync(keepVoiceRoomPreviews: _voiceRoomPreviewsVisible).ConfigureAwait(false);
            }
            else
            {
                AttachSnapshot();
            }

            if (policyError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(policyError).Throw();
        }, cancellationToken);
    }

    public Task SetVideoDisplaySizeAsync(MediaVideoDisplaySize? size, CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            if (size is { } value && (value.Width <= 0 || value.Height <= 0))
                throw new ArgumentOutOfRangeException(nameof(size));
            _videoDisplaySize = size;
            if (_roomLife is not null)
                await _session.SetVideoDisplaySizeAsync(size, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public void SetScreenAudioMuted(bool muted)
    {
        Volatile.Write(ref _audioMuted, muted ? 1 : 0);
    }

    public void SetScreenAudioGain(float gain)
    {
        ValidateGain(gain);
        Volatile.Write(ref _audioGain, gain);
    }

    public void SetScreenPlaybackGain(float gain)
    {
        _voice.SetScreenPlaybackGain(gain);
    }

    public Task PrepareReconnectAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            // A live transport can confirm that the chosen publication ended before reconnect starts.
            if (_roomLife is not null && SelectedVideoTarget is not null &&
                _session.State == MediaConnectionState.Connected)
                await RefreshCatalogCoreAsync(cancellationToken).ConfigureAwait(false);

            // A new room instance republishes the same source with a new SID.
            if (SelectedVideoTarget is { TrackId: not null } selected)
                SelectedVideoTarget = VideoSelectionPolicy.AfterTransportInterruption(selected);
            _recoveringVideoSelection = SelectedVideoTarget is not null;
            Volatile.Write(ref _viewerTransportInterrupted, 1);
            await StopCoreAsync(false).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(() => StopCoreAsync(true), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _operations.WaitAsync().ConfigureAwait(false);
        List<Exception> failures = [];
        try
        {
            try
            {
                await StopCoreAsync(true).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

            foreach (var capture in new IAsyncDisposable[] { _camera, _screen, _audio })
                try
                {
                    await capture.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }

            try
            {
                await DisposePresentersAsync().ConfigureAwait(false);
            }
            catch (AggregateException error)
            {
                failures.AddRange(error.InnerExceptions);
            }
        }
        finally
        {
            _operations.Release();
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task RunAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await action().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task StartCameraCoreAsync(string source, CancellationToken cancellationToken)
    {
        var roomLife = _roomLife ?? throw new InvalidOperationException("Video media is not started.");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(roomLife.Token);
        try
        {
            var publication = await _session.PublishVideoAsync(MediaTrackSource.Camera, "camera",
                    new MediaVideoFormat(1280, 720, Codec: MediaVideoCodec.Av1),
                    _localVideo.CaptureAsync(_camera, source, "local-camera", cancellation.Token), cancellationToken)
                .ConfigureAwait(false);
            lock (_remoteSync)
            {
                _cameraPublication = new SourcePublication(publication, cancellation);
                if (publication is IMediaPublicationVideoDemand demand)
                    demand.VideoDemandChanged += OnCameraVideoDemandChanged;
                UpdateCameraPreparationCore();
            }
            ObservePublication(_cameraPublication);
        }
        catch
        {
            await cancellation.CancelAsync();
            cancellation.Dispose();
            throw;
        }
    }

    private async Task ConfigureScreenAsync(string source, MediaVideoFormat profile,
        CancellationToken cancellationToken)
    {
        profile.Validate();
        if (profile.Width > 3840 || profile.Height > 2160)
            throw new ArgumentOutOfRangeException(nameof(profile), "Screen sharing supports up to 3840 × 2160.");
        if (_screen is IScreenCaptureProfileControl profileControl)
            // The native size returned for preflight is only a startup snapshot.
            // Keep the approved ceiling when a window grows or changes aspect ratio.
            await profileControl.ConfigureAsync(source, profile, cancellationToken).ConfigureAwait(false);
    }

    private async Task StartScreenCoreAsync(string source, MediaVideoFormat profile, CancellationToken cancellationToken)
    {
        var roomLife = _roomLife ?? throw new InvalidOperationException("Video media is not started.");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(roomLife.Token);
        try
        {
            var frames = new ScreenPublicationFrames(sample =>
                _localVideo.CaptureAsync(_screen, source, "local-screen", cancellation.Token, profile, sample));
            var publication = await _session.PublishVideoAsync(MediaTrackSource.Screen, "screen", profile,
                    frames, cancellationToken)
                .ConfigureAwait(false);
            _screenPublication = new SourcePublication(publication, cancellation);
            if (publication is IMediaPublicationVideoDemand demand)
            {
                demand.VideoDemandChanged += OnScreenVideoDemandChanged;
                OnScreenVideoDemandChanged(publication, EventArgs.Empty);
            }

            ObservePublication(_screenPublication);
        }
        catch
        {
            await cancellation.CancelAsync();
            cancellation.Dispose();
            throw;
        }
    }

    private void OnScreenVideoDemandChanged(object? sender, EventArgs args)
    {
        lock (_remoteSync)
        {
            if (_screenPublication?.Publication is not IMediaPublicationVideoDemand demand ||
                !ReferenceEquals(sender, demand)) return;
            UpdateScreenPreparationCore();
        }
    }

    private void OnCameraVideoDemandChanged(object? sender, EventArgs args)
    {
        lock (_remoteSync)
        {
            if (_cameraPublication?.Publication is IMediaPublicationVideoDemand demand &&
                ReferenceEquals(sender, demand)) UpdateCameraPreparationCore();
        }
    }

    private void UpdateCameraPreparationCore()
    {
        var demand = _cameraPublication?.Publication as IMediaPublicationVideoDemand;
        var enabled = (demand?.IsVideoRequested ?? true) || _previewLife is { IsCancellationRequested: false };
        Volatile.Write(ref _cameraPreparationEnabled, enabled ? 1 : 0);
        if (_camera is IVideoFramePreparationControl control) control.SetFramePreparationEnabled(enabled);
    }

    private void UpdateScreenPreparationCore()
    {
        // Capture also feeds the visible local preview. Remote subscription demand
        // alone must not stop it or prevent a cleared preview from receiving a new frame.
        // The media engine skips encoding/publication while no remote viewer needs video.
        var demand = _screenPublication?.Publication as IMediaPublicationVideoDemand;
        var remoteRequested = demand?.IsVideoRequested ?? true;
        var localPreviewVisible = _previewLife is { IsCancellationRequested: false };
        var enabled = remoteRequested || localPreviewVisible || demand?.IsScreenPreviewRequested == true;
        Volatile.Write(ref _screenPreparationEnabled, enabled ? 1 : 0);
        if (_screen is not IVideoCaptureDemandControl control) return;

        var target = remoteRequested ? demand?.CaptureTarget : null;
        if (localPreviewVisible && target?.Size is not null) target = target with { Size = null };
        control.SetCaptureTarget(target);
        control.SetFramePreparationEnabled(enabled);
    }

    private void UpdateLocalPreviewLifetimeCore(bool renew = false)
    {
        var room = _roomLife;
        var enabled = room is not null && (_voiceRoomPreviewsVisible || Volatile.Read(ref _videoReceptionEnabled) != 0);
        if (renew || _previewLife is not null != enabled)
        {
            var previous = _previewLife;
            _previewLife = enabled ? CancellationTokenSource.CreateLinkedTokenSource(room!.Token) : null;
            previous?.Cancel();
            previous?.Dispose();
        }

        UpdateScreenPreparationCore();
        UpdateCameraPreparationCore();
    }

    private async Task StartAudioCoreAsync(string source, CancellationToken cancellationToken)
    {
        await _audio.ValidateRouteAsync(source, _outputId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var roomLife = _roomLife ?? throw new InvalidOperationException("Video media is not started.");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(roomLife.Token);
        try
        {
            var publication = await _session.PublishAudioAsync(MediaTrackSource.ScreenAudio, "screen-audio",
                    new MediaAudioFormat(48_000, 2),
                    CaptureAudioAsync(source, cancellation.Token), cancellationToken)
                .ConfigureAwait(false);
            _audioPublication = new SourcePublication(publication, cancellation);
            _audioSource = source;
            _audioEnabled = true;
            ObservePublication(_audioPublication);
        }
        catch
        {
            await cancellation.CancelAsync();
            cancellation.Dispose();
            throw;
        }
    }

    public IReadOnlyList<MediaQueueDiagnostics> GetQueueDiagnostics()
    {
        return _localVideo.GetQueueDiagnostics();
    }

    private async Task PresentLocalAsync(string sink, VideoFrame frame, LocalPreviewPresentation presentation,
        CancellationToken captureCancellation)
    {
        CancellationToken previewToken;
        lock (_remoteSync)
        {
            if (_previewLife is null || _previewLife.IsCancellationRequested ||
                (sink != "local-screen" && Volatile.Read(ref _videoReceptionEnabled) == 0)) return;
            previewToken = _previewLife.Token;
        }

        try
        {
            await GetPresenter(sink).PresentAsync(frame, presentation.GetToken(previewToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (previewToken.IsCancellationRequested &&
                                                 !captureCancellation.IsCancellationRequested)
        {
        }
    }

    private async IAsyncEnumerable<AudioFrame> CaptureAudioAsync(string source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var enumerator =
            _audio.CaptureAsync(source, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            bool hasFrame;
            try
            {
                hasFrame = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            if (!hasFrame) yield break;
            var frame = enumerator.Current;
            var gain = Volatile.Read(ref _audioMuted) != 0 ? 0f : Volatile.Read(ref _audioGain);
            ApplyAudioGain(frame, gain);
            yield return frame;
        }
    }

    private static void ApplyAudioGain(AudioFrame frame, float gain)
    {
        var samples = frame.Samples.Span;
        for (var i = 0; i < samples.Length; i++) samples[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
    }

    private void ObservePublication(SourcePublication owner)
    {
        if (owner.Publication is IMediaPublicationStatus status)
            _ = ObservePublicationAsync(owner, status);
    }

    private async Task ObservePublicationAsync(SourcePublication owner, IMediaPublicationStatus status)
    {
        try
        {
            Exception? completionError = null;
            try
            {
                await status.Completion.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                completionError = error;
            }

            await _operations.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_cameraPublication, owner) && !ReferenceEquals(_screenPublication, owner) &&
                    !ReferenceEquals(_audioPublication, owner)) return;
                var interrupted = Volatile.Read(ref _transportInterrupted) != 0 ||
                                  _session.State != MediaConnectionState.Connected;
                if (interrupted) Volatile.Write(ref _transportInterrupted, 1);
                string stage;
                if (ReferenceEquals(_cameraPublication, owner))
                {
                    stage = "CameraPublication";
                    if (!interrupted) _cameraSource = null;
                    await StopCameraCoreAsync().ConfigureAwait(false);
                    if (!interrupted && (status.Failure is not null || completionError is not null))
                        ErrorCode = "CameraUnavailable";
                }
                else if (ReferenceEquals(_screenPublication, owner))
                {
                    stage = "ScreenPublication";
                    if (!interrupted)
                    {
                        _screenRequest = null;
                        _audioSource = null;
                        _audioEnabled = false;
                    }

                    await StopScreenCoreAsync().ConfigureAwait(false);
                    if (!interrupted && (status.Failure is not null || completionError is not null))
                        ErrorCode = "ScreenUnavailable";
                }
                else if (ReferenceEquals(_audioPublication, owner))
                {
                    stage = "ScreenAudioPublication";
                    if (!interrupted) _audioEnabled = false;
                    await StopAudioCoreAsync().ConfigureAwait(false);
                    if (!interrupted && (status.Failure is not null || completionError is not null))
                        ErrorCode = status.Failure is ScreenAudioRouteUnsafeException ||
                                    completionError is ScreenAudioRouteUnsafeException
                            ? "ScreenAudioRouteUnsafe"
                            : "ScreenAudioUnavailable";
                }
                else
                {
                    return;
                }

                if (!interrupted && (status.Failure ?? completionError) is { } failure)
                    ClientFailureDiagnostics.Record(failure, "Media.VideoPublication", ClientFailureLevel.Error,
                        stage: stage, failureCode: ErrorCode);
                PublishChanged();
            }
            catch (Exception error)
            {
                ErrorCode = "VideoUnavailable";
                Debug.WriteLine($"Video publication observer failed: {error.GetType().Name}");
                ClientFailureDiagnostics.Record(error, "Media.VideoPublicationObserver", ClientFailureLevel.Error,
                    stage: "ObservePublication", failureCode: ErrorCode);
                PublishChanged();
            }
            finally
            {
                _operations.Release();
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Video publication observer stopped unexpectedly: {error}");
            ClientFailureDiagnostics.Record(error, "Media.VideoPublicationObserver", ClientFailureLevel.Error,
                stage: "ObserverStopped", failureCode: ErrorCode);
        }
    }

    private void OnMediaStateChanged(object? sender, MediaConnectionStateChangedEventArgs args)
    {
        if (args.State == MediaConnectionState.Connected) return;
        Volatile.Write(ref _transportInterrupted, 1);
        Volatile.Write(ref _viewerTransportInterrupted, 1);
    }

    private async Task StopCameraCoreAsync()
    {
        SourcePublication? owner;
        lock (_remoteSync)
        {
            owner = _cameraPublication;
            _cameraPublication = null;
            if (owner?.Publication is IMediaPublicationVideoDemand demand)
                demand.VideoDemandChanged -= OnCameraVideoDemandChanged;
            UpdateCameraPreparationCore();
        }
        List<Exception> failures = [];
        try
        {
            await StopPublicationAsync(owner).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await ClearPresenterAsync("local-camera").ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task StopSourcesCoreAsync(bool camera, bool screen, bool audio)
    {
        List<Exception> failures = [];
        foreach (var owner in new[]
                 {
                     camera ? _cameraPublication : null, screen ? _screenPublication : null,
                     audio ? _audioPublication : null
                 })
            try
            {
                if (owner is not null)
                    await owner.Cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (camera)
            try
            {
                await StopCameraCoreAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (screen)
            try
            {
                await StopScreenCoreAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
        else if (audio)
            try
            {
                await StopAudioCoreAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task StopScreenCoreAsync()
    {
        SourcePublication? owner;
        lock (_remoteSync)
        {
            owner = _screenPublication;
            _screenPublication = null;
            if (owner?.Publication is IMediaPublicationVideoDemand demand)
                demand.VideoDemandChanged -= OnScreenVideoDemandChanged;
            if (_screen is IVideoCaptureDemandControl captureControl)
                captureControl.SetCaptureTarget(null);
            Volatile.Write(ref _screenPreparationEnabled, 1);
            if (_screen is IVideoCaptureDemandControl control) control.SetFramePreparationEnabled(true);
        }

        List<Exception> failures = [];
        try
        {
            if (owner is not null)
                await owner.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await StopAudioCoreAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await StopPublicationAsync(owner).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await ClearPresenterAsync("local-screen").ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task StopAudioCoreAsync()
    {
        var owner = _audioPublication;
        _audioPublication = null;
        await StopPublicationAsync(owner).ConfigureAwait(false);
    }

    private static async Task StopPublicationAsync(SourcePublication? owner)
    {
        if (owner is null) return;
        List<Exception> failures = [];
        try
        {
            await owner.Cancellation.CancelAsync();
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            await owner.Publication.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        finally
        {
            owner.Cancellation.Dispose();
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private async Task StopCoreAsync(bool clearIntent)
    {
        CancellationTokenSource? roomLife;
        CancellationTokenSource? previewLife;
        lock (_remoteSync)
        {
            roomLife = _roomLife;
            _roomLife = null;
            previewLife = _previewLife;
            _previewLife = null;
            // Camera, screen and audio are linked to the room. Signal all three before awaiting native teardown.
            roomLife?.Cancel();
            previewLife?.Cancel();
            _thumbnailCapture?.Cancellation.Cancel();
        }

        _session.TrackSubscribed -= OnTrackSubscribed;
        _session.TrackUnsubscribed -= OnTrackUnsubscribed;
        _session.StateChanged -= OnMediaStateChanged;
        if (_trackEvents is not null) _trackEvents.RemoteTracksChanged -= OnRemoteTracksChanged;

        List<Exception> failures = [];
        foreach (var stop in new Func<Task>[]
                 {
                     () => StopThumbnailCoreAsync(), StopCameraCoreAsync, StopScreenCoreAsync, StopRemoteAsync,
                     DisposePresentersAsync
                 })
            try
            {
                await stop().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (_catalogTask is not null)
            try
            {
                await _catalogTask.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (_thumbnailTask is not null)
            try
            {
                await _thumbnailTask.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        previewLife?.Dispose();
        roomLife?.Dispose();
        _catalogTask = null;
        Volatile.Write(ref _remoteTracks, []);
        _thumbnailTimes.Clear();
        if (clearIntent)
        {
            _cameraSource = null;
            _screenRequest = null;
            _audioSource = null;
            _audioEnabled = false;
            SelectedVideoTarget = null;
            _recoveringVideoSelection = false;
            Volatile.Write(ref _viewerTransportInterrupted, 0);
            _catalogVisible = false;
            _visibleThumbnailTracks = null;
            Volatile.Write(ref _voiceRoomPreviewsVisible, false);
            _permissions = new HashSet<string>(StringComparer.Ordinal);
            Volatile.Write(ref _transportInterrupted, 0);
            ErrorCode = null;
        }

        PublishChanged();
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    /// <summary>Remove denied requests even when reconnect stops before a new video room starts.</summary>
    public Task RestrictRecoveryAsync(IReadOnlyList<string> allowedSources, ScreenSharePreset? maximumPreset)
    {
        return RunAsync(() =>
        {
            ClearDeniedIntent(allowedSources, maximumPreset);
            return Task.CompletedTask;
        }, CancellationToken.None);
    }

    private void ClearDeniedIntent(IReadOnlyCollection<string> allowedSources, ScreenSharePreset? maximumPreset = null)
    {
        if (!allowedSources.Contains("camera")) _cameraSource = null;
        if (!allowedSources.Contains("screen_share") ||
            maximumPreset is { } ceiling && RequestedScreenQuality is { } quality &&
            !MediaQualityPolicy.IsWithin(quality, ceiling))
        {
            _screenRequest = null;
            _audioSource = null;
            _audioEnabled = false;
        }

        if (allowedSources.Contains("screen_share_audio")) return;

        _audioSource = null;
        _audioEnabled = false;
    }

    private async Task RestoreSourceAsync(Func<Task> start, string errorCode)
    {
        if (!CanRestoreSources()) return;
        try
        {
            await start().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!CanRestoreSources()) return;
            ErrorCode = errorCode;
            switch (errorCode)
            {
                case "CameraUnavailable":
                    {
                        _cameraSource = null;
                    }
                    break;
                case "ScreenUnavailable":
                    {
                        _screenRequest = null;
                        _audioEnabled = false;
                    }
                    break;
                default:
                    {
                        _audioEnabled = false;
                    }
                    break;
            }
        }
    }

    private bool CanRestoreSources() =>
        _session.State == MediaConnectionState.Connected && Volatile.Read(ref _transportInterrupted) == 0;

    private async Task RestoreInterruptedSourcesAsync(CancellationToken cancellationToken)
    {
        var originalCamera = _cameraPublication;
        var originalScreen = _screenPublication;
        var originalAudio = _audioPublication;
        // Only publications from before the interruption can need replacement.
        // Recheck them after asynchronous stop and publish operations on the other sources.
        var firstPass = true;
        while (CanRestoreSources())
        {
            var camera = NeedsRestart(_cameraPublication, originalCamera);
            var screen = NeedsRestart(_screenPublication, originalScreen);
            var audio = NeedsRestart(_audioPublication, originalAudio);
            if (camera || screen || audio)
                await StopSourcesCoreAsync(camera, screen, audio).ConfigureAwait(false);
            else if (!firstPass) return;

            await RestoreAllowedSourcesAsync(cancellationToken).ConfigureAwait(false);
            firstPass = false;
        }

        Volatile.Write(ref _transportInterrupted, 1);
        return;

        bool NeedsRestart(SourcePublication? current, SourcePublication? original) =>
            current is not null && ReferenceEquals(current, original) && !_session.IsPublicationActive(current.Publication);
    }

    private async Task RestoreAllowedSourcesAsync(CancellationToken cancellationToken)
    {
        if (_cameraPublication is null && _cameraSource is not null)
            await RestoreSourceAsync(() => StartCameraCoreAsync(_cameraSource, cancellationToken), "CameraUnavailable")
                .ConfigureAwait(false);
        if (_screenRequest is not { } screen) return;
        await screen.RecoverAsync(async token =>
        {
            if (_screenPublication is null)
                await RestoreSourceAsync(async () =>
                {
                    await ConfigureScreenAsync(screen.Source, screen.Profile, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    await StartScreenCoreAsync(screen.Source, screen.Profile, token).ConfigureAwait(false);
                }, "ScreenUnavailable").ConfigureAwait(false);
            if (_screenPublication is not null && _audioPublication is null && _audioEnabled && _audioSource is not null)
                await RestoreSourceAsync(() => StartAudioCoreAsync(_audioSource, token),
                    "ScreenAudioUnavailable").ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCatalogAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                ThumbnailCapture? thumbnail = null;
                await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_roomLife is null || cancellationToken.IsCancellationRequested) return;
                    await RefreshCatalogCoreAsync(cancellationToken).ConfigureAwait(false);
                    if (_thumbnailTask?.IsCompleted == true) _thumbnailTask = null;
                    thumbnail = BeginThumbnailCore(cancellationToken);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    ErrorCode = "VideoUnavailable";
                    PublishChanged();
                }
                finally
                {
                    _operations.Release();
                }

                if (thumbnail is not null)
                    _thumbnailTask = CompleteThumbnailAsync(thumbnail, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshCatalogCoreAsync(CancellationToken cancellationToken)
    {
        var feedRevision = Interlocked.Read(ref _catalogEventRevision);
        var tracks = await _session.GetRemoteTracksAsync(cancellationToken).ConfigureAwait(false);
        bool changed;
        lock (_catalogSync)
        {
            if (Interlocked.Read(ref _catalogEventRevision) != feedRevision)
                tracks = RemoteTracks;
            changed = !RemoteTracks.SequenceEqual(tracks);
            Volatile.Write(ref _remoteTracks, tracks);
        }

        if (changed) PublishChanged();

        if (_roomLife is not null && SelectedVideoTarget is not null && _session.State == MediaConnectionState.Connected)
        {
            if (Interlocked.Exchange(ref _viewerTransportInterrupted, 0) != 0)
            {
                // Keep the user's source choice only across an observed transport
                // interruption. A normal publication ending still clears its SID.
                var recovering = VideoSelectionPolicy.AfterTransportInterruption(SelectedVideoTarget);
                _recoveringVideoSelection = true;
                await SelectVideoCoreAsync(recovering, cancellationToken).ConfigureAwait(false);
            }

            if (VideoSelectionPolicy.FindResumedScreen(SelectedVideoTarget, _recoveringVideoSelection, tracks) is
                { } resumed)
            {
                await SelectVideoCoreAsync(resumed, cancellationToken)
                    .ConfigureAwait(false);
                _recoveringVideoSelection = false;
            }

            if (VideoSelectionPolicy.ShouldClearSelection(SelectedVideoTarget, tracks, _session.SelectedVideoTarget))
            {
                await SelectVideoCoreAsync(null, cancellationToken).ConfigureAwait(false);
            }
        }

        var currentTrackIds = tracks.Select(track => track.TrackId).ToHashSet(StringComparer.Ordinal);
        string[] cachedSinks;
        lock (_remoteSync)
        {
            cachedSinks = [.. _presenters.Keys.Where(id => id.StartsWith("snapshot:", StringComparison.Ordinal))];
        }

        foreach (var sink in cachedSinks.Where(id => !currentTrackIds.Contains(id[9..])))
        {
            _thumbnailTimes.Remove(sink[9..]);
            IVideoFramePresenter? presenter;
            lock (_remoteSync)
            {
                _presenters.Remove(sink, out presenter);
            }

            if (presenter is not null) await presenter.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var trackId in _thumbnailTimes.Keys.Where(id => !currentTrackIds.Contains(id)).ToArray())
            _thumbnailTimes.Remove(trackId);
        AttachSnapshot();
    }

    private void OnRemoteTracksChanged(object? sender, MediaRemoteTracksChangedEventArgs args)
    {
        lock (_catalogSync)
        {
            if (args.Revision <= _catalogEventRevision) return;
            _catalogEventRevision = args.Revision;
            Volatile.Write(ref _remoteTracks, args.Tracks);
        }

        PublishChanged();
    }

    private ThumbnailCapture? BeginThumbnailCore(CancellationToken roomToken)
    {
        // Let the current request finish within its three-second deadline, including slower cameras.
        if (_thumbnailCapture is not null || !CanCaptureThumbnail ||
            _session.State != MediaConnectionState.Connected || _roomLife is null)
            return null;
        var now = DateTimeOffset.UtcNow;
        var videoEnabled = Volatile.Read(ref _videoReceptionEnabled) != 0;
        var candidates = RemoteStreams.Where(item =>
            !videoEnabled || !VideoThumbnailPolicy.IsSelectedPublisher(item, SelectedVideoTarget));
        var track = VideoThumbnailPolicy.Select(candidates, _thumbnailTimes, now, _voiceRoomPreviewsVisible,
            CanCaptureCatalog, _visibleThumbnailTracks);
        if (track is null) return null;
        // Bound failed attempts as well: retry on explicit refresh or after the normal cache lifetime.
        _thumbnailTimes[track.TrackId] = now;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(roomToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(3));
        var sampling = new ThumbnailCapture(track, _roomLife, cancellation);
        lock (_remoteSync)
        {
            _thumbnailCapture = sampling;
        }

        // Subscription setup may wait for the network. Keep it outside the coordinator's
        // operation gate; the session still serializes commands and their acknowledgements.
        sampling.Frame = Task.Run(() => StartThumbnailAsync(sampling, cancellation.Token),
            CancellationToken.None);
        return sampling;
    }

    private async Task<VideoFrame?> StartThumbnailAsync(ThumbnailCapture sampling, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sampling.SeparatePreview)
                return await _session.GetScreenPreviewAsync(sampling.Track, cancellationToken).ConfigureAwait(false);
            await _session.SetThumbnailTrackAsync(sampling.TrackId, cancellationToken).ConfigureAwait(false);
            return await CaptureThumbnailAsync(sampling.TrackId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // An optional preview must not interrupt explicit viewing or voice.
            return null;
        }
    }

    private async Task<VideoFrame?> CaptureThumbnailAsync(string trackId, CancellationToken cancellationToken)
    {
        VideoFrame? thumbnail = null;
        try
        {
            IMediaSubscription? subscription;
            while ((subscription = _session.GetActiveSubscriptions()
                       .FirstOrDefault(item => item.Track.TrackId == trackId)) is null)
                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            await using var reader =
                subscription.ReadVideoAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            if (!await reader.MoveNextAsync().ConfigureAwait(false)) return null;
            using var frame = reader.Current;
            cancellationToken.ThrowIfCancellationRequested();
            thumbnail = VideoThumbnail.Copy(frame);
            return thumbnail;
        }
        catch (Exception)
        {
            /* An unavailable preview does not interrupt voice or explicit viewing. */
            thumbnail?.Dispose();
            return null;
        }
    }

    private async Task CompleteThumbnailAsync(ThumbnailCapture sampling, CancellationToken roomToken)
    {
        using var thumbnail = await sampling.Frame.ConfigureAwait(false);
        try
        {
            // Teardown holds the gate while awaiting this catalog worker: cancellation must abort this wait.
            await _operations.WaitAsync(roomToken).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_thumbnailCapture, sampling)) return;
                try
                {
                    if (thumbnail is not null && ReferenceEquals(_roomLife, sampling.Room) && CanCaptureThumbnail &&
                        !sampling.Cancellation.IsCancellationRequested &&
                        _session.State == MediaConnectionState.Connected &&
                        IsThumbnailRequested(sampling.TrackId))
                        // Static ownership belongs to the room/cache, never the transient reader cancellation.
                        await GetPresenter("snapshot:" + sampling.TrackId).PresentAsync(thumbnail, roomToken)
                            .ConfigureAwait(false);
                }
                finally
                {
                    await StopThumbnailCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _operations.Release();
            }
        }
        catch (OperationCanceledException) when (roomToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            /* A failed static preview does not interrupt publication or explicit viewing. */
        }
    }

    private bool CanCaptureCatalog => _catalogVisible && Volatile.Read(ref _videoReceptionEnabled) != 0;

    private bool CanCaptureThumbnail => _voiceRoomPreviewsVisible || CanCaptureCatalog;

    private bool IsThumbnailRequested(string id) => RemoteStreams.Any(item => item.TrackId == id &&
        VideoThumbnailPolicy.IsRequested(item, _voiceRoomPreviewsVisible, CanCaptureCatalog, _visibleThumbnailTracks));

    private Task StopHiddenThumbnailAsync() =>
        _thumbnailCapture is { } sampling && !IsThumbnailRequested(sampling.TrackId)
            ? StopThumbnailCoreAsync() : Task.CompletedTask;

    private async Task StopThumbnailCoreAsync(bool selectingVideo = false)
    {
        ThumbnailCapture? sampling;
        lock (_remoteSync)
        {
            sampling = _thumbnailCapture;
            _thumbnailCapture = null;
            sampling?.Cancellation.Cancel();
        }

        if (sampling is null) return;
        if (selectingVideo)
        {
            // SelectVideoAsync clears the thumbnail in the session. The pending
            // subscription drains its acknowledgement under the session's gate.
            _ = RetireThumbnailAsync(sampling);
            return;
        }
        // The frame worker never takes _operations, so explicit viewing and teardown can retire its reader here.
        await sampling.Frame.ConfigureAwait(false);
        sampling.Cancellation.Dispose();
        if (sampling.SeparatePreview) return;
        try
        {
            await _session.SetThumbnailTrackAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            /* Room teardown also closes every temporary decoded lease. */
        }
    }

    private static async Task RetireThumbnailAsync(ThumbnailCapture sampling)
    {
        try { await sampling.Frame.ConfigureAwait(false); }
        finally { sampling.Cancellation.Dispose(); }
    }

    private void AttachSnapshot()
    {
        lock (_remoteSync)
        {
            if (_roomLife is null || Volatile.Read(ref _videoReceptionEnabled) == 0) return;
            foreach (var subscription in _session.GetActiveSubscriptions())
                OnTrackSubscribed(_session, new MediaTrackSubscribedEventArgs(subscription.Track, subscription));
        }
    }

    private void OnTrackSubscribed(object? sender, MediaTrackSubscribedEventArgs args)
    {
        if (args.Track.Kind != MediaTrackKind.Video ||
            args.Track.Source is not (MediaTrackSource.Camera or MediaTrackSource.Screen)) return;
        lock (_remoteSync)
        {
            var roomLife = _roomLife;
            if (roomLife is null || Volatile.Read(ref _videoReceptionEnabled) == 0) return;
            if (_remote.TryGetValue(args.Track.TrackId, out var sameTrack) &&
                ReferenceEquals(sameTrack.Subscription, args.Subscription) &&
                !sameTrack.Cancellation.IsCancellationRequested) return;
            if (SelectedVideoTarget is null || args.Track.ParticipantIdentity != SelectedVideoTarget.ParticipantIdentity ||
                args.Track.Source != SelectedVideoTarget.Source
                || (SelectedVideoTarget.TrackId is { } selectedId && selectedId != args.Track.TrackId)) return;
            var sink = "remote-video:" + args.Track.TrackId;
            // SID changes during resize/rejoin still replace the sole expanded consumer.
            var previous = _remote.Values.LastOrDefault(item => !item.Task.IsCompleted);
            previous?.Cancellation.Cancel();
            var owner = new RemoteVideo(sink, args.Subscription,
                CancellationTokenSource.CreateLinkedTokenSource(roomLife.Token));
            _remote[args.Track.TrackId] = owner;
            owner.Task = RunRemoteAsync(args.Subscription, owner, previous);
        }
    }

    private void OnTrackUnsubscribed(object? sender, MediaTrackUnsubscribedEventArgs args)
    {
        lock (_remoteSync)
        {
            if (_remote.TryGetValue(args.Track.TrackId, out var owner) &&
                ReferenceEquals(owner.Subscription, args.Subscription))
                owner.Cancellation.Cancel();
        }
    }

    private async Task RunRemoteAsync(IMediaSubscription subscription, RemoteVideo owner, RemoteVideo? previous)
    {
        try
        {
            if (previous is not null)
                try
                {
                    await previous.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (previous.Cancellation.IsCancellationRequested)
                {
                }
                catch (Exception error)
                {
                    Debug.WriteLine($"Previous remote video worker failed: {error}");
                }

            await foreach (var frame in subscription.ReadVideoAsync(owner.Cancellation.Token).ConfigureAwait(false))
                using (frame)
                {
                    await GetPresenter(owner.Sink).PresentAsync(frame, owner.Cancellation.Token).ConfigureAwait(false);
                    var trackId = subscription.Track.TrackId;
                    if (!CanCaptureCatalog || _visibleThumbnailTracks?.Contains(trackId) != true ||
                        DateTimeOffset.UtcNow - owner.LastSnapshot < VideoThumbnailPolicy.RefreshInterval(false))
                        continue;

                    owner.LastSnapshot = DateTimeOffset.UtcNow;
                    try
                    {
                        using var snapshot = VideoThumbnail.Copy(frame);
                        await GetPresenter("snapshot:" + trackId).PresentAsync(snapshot, owner.Cancellation.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Debug.WriteLine($"Video thumbnail failed: {error}");
                    }
                }
        }
        catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            ErrorCode = "VideoUnavailable";
            ClientFailureDiagnostics.Record(error, "Media.RemoteVideoStream",
                stage: "ReadOrPresent", failureCode: ErrorCode);
            PublishChanged();
        }
        finally
        {
            IVideoFramePresenter? retiredPresenter = null;
            lock (_remoteSync)
            {
                // Keep the retiring owner discoverable until its sink is disposed, so a replacement waits for it.
                if (!_remote.Values.Any(item => !ReferenceEquals(item, owner) && item.Sink == owner.Sink))
                    _presenters.Remove(owner.Sink, out retiredPresenter);
            }

            if (retiredPresenter is not null)
                try
                {
                    await retiredPresenter.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Debug.WriteLine($"Retired video presenter cleanup failed: {error}");
                }

            lock (_remoteSync)
            {
                if (_remote.TryGetValue(subscription.Track.TrackId, out var current) && ReferenceEquals(current, owner))
                    _remote.Remove(subscription.Track.TrackId);
            }

            owner.Cancellation.Dispose();
        }
    }

    private async Task StopRemoteAsync()
    {
        RemoteVideo[] owners;
        lock (_remoteSync)
        {
            owners = [.. _remote.Values];
            foreach (var owner in owners) owner.Cancellation.Cancel();
        }

        foreach (var owner in owners) await owner.Task.ConfigureAwait(false);
    }

    private IVideoFramePresenter GetPresenter(string sink)
    {
        lock (_remoteSync)
        {
            if (!_presenters.TryGetValue(sink, out var presenter))
                _presenters[sink] = presenter = _presenterFactory(sink);
            return presenter;
        }
    }

    private Task ClearPresenterAsync(string sink)
    {
        lock (_remoteSync)
        {
            return _presenters.TryGetValue(sink, out var presenter) ? presenter.ClearAsync() : Task.CompletedTask;
        }
    }

    private async Task ClearPresentersAsync(bool keepVoiceRoomPreviews = false)
    {
        IVideoFramePresenter[] presenters;
        lock (_remoteSync)
        {
            presenters = [.. _presenters
                .Where(item => !keepVoiceRoomPreviews ||
                    item.Key != "local-screen" && !item.Key.StartsWith("snapshot:", StringComparison.Ordinal))
                .Select(item => item.Value)];
        }

        foreach (var presenter in presenters) await presenter.ClearAsync().ConfigureAwait(false);
    }

    private async Task DisposePresentersAsync()
    {
        IVideoFramePresenter[] presenters;
        lock (_remoteSync)
        {
            presenters = [.. _presenters.Values];
            _presenters.Clear();
        }

        List<Exception> failures = [];
        foreach (var presenter in presenters)
            try
            {
                await presenter.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private void RequireRoom()
    {
        if (_roomLife is null) throw new InvalidOperationException("Join a media room first.");
    }

    private static void RequirePermission(bool allowed)
    {
        if (!allowed) throw new UnauthorizedAccessException("The media source is not allowed.");
    }

    private static void ValidateGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(gain));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void PublishChanged()
    {
        var changed = Changed;
        if (changed is null) return;
        foreach (Action handler in changed.GetInvocationList())
            try
            {
                handler();
            }
            catch (Exception error)
            {
                Debug.WriteLine($"Video change notification failed: {error}");
            }
    }

    /// <summary>Keeps cancellation of an in-flight recovery scoped to one manually selected source.</summary>
    private sealed class ScreenRequest(string source, MediaVideoFormat profile, ScreenShareQualityDto quality)
    {
        private readonly Lock _sync = new();
        private CancellationTokenSource? _recovery;
        private int _stops;

        public string Source { get; } = source;
        public MediaVideoFormat Profile { get; } = profile;
        public ScreenShareQualityDto Quality { get; } = quality;
        public bool RetryPending { get; private set; }

        public void Suspend()
        {
            lock (_sync)
            {
                Interlocked.Increment(ref _stops);
                _recovery?.Cancel();
            }
        }

        public void Resume() => Interlocked.Decrement(ref _stops);

        public async Task RecoverAsync(Func<CancellationToken, Task> recover, CancellationToken cancellationToken)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_sync)
            {
                RetryPending = Volatile.Read(ref _stops) != 0;
                if (RetryPending) return;
                _recovery = attempt;
            }

            try
            {
                await recover(attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // An accepted stop clears the request. If the caller cancels it, retry on the next grant.
                RetryPending = true;
            }
            finally
            {
                lock (_sync) _recovery = null;
            }
        }
    }

    /// <summary>Binds a queued stop to the same manually selected source across a change of admission.</summary>
    public sealed class ScreenRecoverySuspension : IDisposable
    {
        private readonly VideoMediaCoordinator _owner;
        private ScreenRequest? _request;

        internal ScreenRecoverySuspension(VideoMediaCoordinator owner)
        {
            _owner = owner;
            _request = Volatile.Read(ref owner._screenRequest);
            _request?.Suspend();
        }

        public bool IsCurrent => Volatile.Read(ref _request) is { } request &&
                                 ReferenceEquals(request, Volatile.Read(ref _owner._screenRequest));

        public void Dispose() => Interlocked.Exchange(ref _request, null)?.Resume();
    }

    /// <summary>Owns the cancellation boundary for one local capture and its native publication.</summary>
    private sealed class SourcePublication(IMediaPublication publication, CancellationTokenSource cancellation)
    {
        public IMediaPublication Publication { get; } = publication;
        public CancellationTokenSource Cancellation { get; } = cancellation;
    }

    /// <summary>Owns one room's cancellable thumbnail reader; the catalog alone disposes its copied frame.</summary>
    private sealed class ThumbnailCapture(
        MediaRemoteTrack track,
        CancellationTokenSource room,
        CancellationTokenSource cancellation)
    {
        public MediaRemoteTrack Track { get; } = track;
        public string TrackId => Track.TrackId;
        public bool SeparatePreview => Track is { Source: MediaTrackSource.Screen, HasScreenPreview: true };
        public CancellationTokenSource Room { get; } = room;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<VideoFrame?> Frame { get; set; } = Task.FromResult<VideoFrame?>(null);
    }


    /// <summary>Serializes replacement of a participant's presenter while retiring the prior remote worker.</summary>
    private sealed class RemoteVideo(string sink, IMediaSubscription subscription, CancellationTokenSource cancellation)
    {
        public string Sink { get; } = sink;
        public IMediaSubscription Subscription { get; } = subscription;
        public DateTimeOffset LastSnapshot { get; set; }
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
    }
}
