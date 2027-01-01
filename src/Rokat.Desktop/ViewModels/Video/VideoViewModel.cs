using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Media;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Video;
using Rokat.Desktop.Services.Cache;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Video;
using Serilog;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Owns explicit room stream selection, a movable viewer and the shared source picker.</summary>
public sealed partial class VideoViewModel : ObservableObject, IDisposable
{
    private static readonly PropertyInfo[] PresentationProperties = [.. typeof(VideoViewModel).GetProperties()
        .Where(item => item.Name is not (nameof(IsSelectedStreamPending) or nameof(HasCallScreen) or
                           nameof(IsViewingCallScreen) or nameof(ViewerStatusText) or nameof(HasViewerStatus)) &&
                       (item.PropertyType == typeof(string) || item.PropertyType == typeof(TextValue) ||
                        item.PropertyType == typeof(bool)))];

    private readonly PresentationChangeTracker _presentationChanges = new();
    private readonly ILogger _logger;
    private readonly IEventSoundPlayer? _eventSounds;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _mediaTransitions;
    private readonly CancellationTokenSource _lifetime = new();
    private GlobalMediaCoordinator? _media;
    private bool _disposed;
    private bool _videoVisible = true;
    private string? _operationError;
    private ScreenCaptureProfileUnavailableException? _unavailableScreenProfile;
    private long _sourceVersion;
    private CurrentVoiceSession? _catalogSession;
    private CaptureSource? _publishedScreen;
    private readonly VideoPresenterRegistry _presenters = new();
    private bool? _notifiedStreamPending;
    private ViewerStatus _notifiedViewerStatus;

    [ObservableProperty] public partial CaptureSource? SelectedCamera { get; set; }
    [ObservableProperty] public partial CaptureSource? SelectedScreen { get; set; }

    [NotifyPropertyChangedFor(nameof(IsScreenSourceSelected))]
    [ObservableProperty]
    public partial PublishSourceChoice? SelectedPublishSource { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedScreenAudio))]
    public partial ScreenAudioChoice? SelectedAudio { get; set; }

    [NotifyPropertyChangedFor(nameof(ViewerImage))]
    [ObservableProperty]
    public partial Bitmap? SelectedStreamImage { get; set; }

    [ObservableProperty] public partial Bitmap? LocalCamera { get; set; }
    [ObservableProperty] public partial Bitmap? LocalScreen { get; set; }
    [ObservableProperty] public partial bool IsPublishPanelOpen { get; set; }

    [NotifyCanExecuteChangedFor(nameof(MinimizeViewerCommand), nameof(ExpandViewerCommand), nameof(DetachViewerCommand),
        nameof(ReturnViewerCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopViewedPublicationCommand), nameof(RefreshSourcesCommand),
        nameof(StartPublishCommand), nameof(StopCameraCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopScreenCommand), nameof(StartScreenAudioCommand),
        nameof(StopScreenAudioCommand), nameof(OpenStreamCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopWatchingCommand),
        nameof(OpenPublishPanelCommand), nameof(ClosePublishPanelCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectPublishSourceCommand))]
    [ObservableProperty]
    public partial bool Busy { get; set; }

    [ObservableProperty] public partial bool ScreenAudioMuted { get; set; }
    [ObservableProperty] public partial double ScreenAudioVolume { get; set; } = 100;
    [ObservableProperty] public partial double ScreenPlaybackVolume { get; set; } = 100;

    public VideoViewModel(ILogger logger, SemaphoreSlim mediaTransitions,
        Func<MediaTrackSource, IVideoCapture>? previewCaptureFactory = null, IEventSoundPlayer? eventSounds = null)
    {
        _logger = logger;
        _eventSounds = eventSounds;
        _mediaTransitions = mediaTransitions;
        _previewCaptureFactory = previewCaptureFactory;
        _cacheRegistration = ClientCache.Shared.Register(ClearImageCachesAsync, ResumeImageLoading);
        InitializePublisherFlow();
    }

    private ObservableCollection<CaptureSource> Cameras { get; } = [];
    private ObservableCollection<CaptureSource> Screens { get; } = [];
    public ObservableCollection<PublishSourceChoice> PublishSources { get; } = [];
    public ObservableCollection<PublishSourceChoice> ApplicationSources { get; } = [];
    public ObservableCollection<PublishSourceChoice> DisplaySources { get; } = [];
    public ObservableCollection<PublishSourceChoice> CameraSources { get; } = [];
    public ObservableCollection<ScreenAudioChoice> AudioSources { get; } = [];
    public ObservableCollection<RemoteStreamTileViewModel> RemoteStreams { get; } = [];

    [RelayCommand(CanExecute = nameof(CanExecuteRefreshSources))]
    private Task RefreshSources()
    {
        return RunAsync(() => RefreshSourcesAsync(true), false);
    }

    private bool CanExecuteRefreshSources()
    {
        return _media is not null && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStartPublish))]
    private Task StartPublish()
    {
        if (SelectedPublishSource is not { } source) return Task.CompletedTask;
        // Bind confirmation to the panel generation that was open when the command was invoked.
        var cancellation = _publisherCancellation?.Token ?? _lifetime.Token;
        return RunAsync(() => StartPublishAsync(source, cancellation));
    }

    private bool CanExecuteStartPublish()
    {
        return CanStartPublish && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStopCamera))]
    private Task StopCameraAsync()
    {
        return RunAsync(() => _media!.StopCameraAsync(_lifetime.Token), stopPublication: true);
    }

    private bool CanExecuteStopCamera()
    {
        return CameraPublishing && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStopScreen))]
    private Task StopScreenAsync()
    {
        return RunAsync(() => _media!.StopScreenAsync(_lifetime.Token), stopPublication: true);
    }

    private bool CanExecuteStopScreen()
    {
        return ScreenPublishing && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStartScreenAudio))]
    private Task StartScreenAudioAsync()
    {
        return RunAsync(() =>
            GetSelectedAudioSource(_media?.Video?.ScreenSourceId) is { } audio
                ? _media!.StartScreenAudioAsync(audio, _lifetime.Token)
                : Task.CompletedTask);
    }

    private bool CanExecuteStartScreenAudio()
    {
        return ScreenPublishing && GetSelectedAudioSource(_media?.Video?.ScreenSourceId) is not null && !Busy;
    }

    private string? GetSelectedAudioSource(string? screenId)
    {
        return CanPublishScreenAudio && SelectedAudio is { } audio &&
               AudioSources.Contains(audio) && audio.IsForScreen(screenId)
            ? audio.SourceId
            : null;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStopScreenAudio))]
    private Task StopScreenAudioAsync()
    {
        return RunAsync(() => _media!.SetScreenAudioEnabledAsync(false, _lifetime.Token), stopPublication: true);
    }

    private bool CanExecuteStopScreenAudio()
    {
        return ScreenAudioPublishing && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteOpenStream))]
    private Task OpenStreamAsync(RemoteStreamTileViewModel? tile)
    {
        return RunAsync(async () =>
        {
            if (tile is null || !RemoteStreams.Contains(tile)) return;
            await OpenViewerAsync(tile);
        });
    }

    private bool CanExecuteOpenStream(RemoteStreamTileViewModel? tile)
    {
        return HasVoice && tile is not null && RemoteStreams.Contains(tile) && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStopWatching))]
    private Task StopWatchingAsync()
    {
        if (!IsViewerEnded && _media?.PlaybackSession is not null)
        {
            WatchScreenForSounds(null);
            SelectedStream = null;
            _openingViewer?.Cancel();
            return RunAsync(async () =>
            {
                var media = _media!;
                await media.SelectVideoStreamAsync(null, _lifetime.Token);
                await media.SetVideoCatalogVisibleAsync(false, _lifetime.Token);
            });
        }

        SelectedStream = null;
        return Task.CompletedTask;
    }

    private bool CanExecuteStopWatching()
    {
        return _viewing is not null && (!Busy || _openingViewer is not null);
    }

    [RelayCommand(CanExecute = nameof(PublisherAvailable))]
    private void OpenPublishPanel()
    {
        IsPublishPanelOpen = true;
        if (!Busy) RefreshSourcesCommand.Execute(null);
    }

    [RelayCommand]
    private void ClosePublishPanel()
    {
        IsPublishPanelOpen = false;
    }

    [RelayCommand]
    private void SelectPublishSource(PublishSourceChoice? source)
    {
        if (source is not null && PublishSources.Contains(source)) SelectedPublishSource = source;
    }

    public bool HasVoice => _media?.PlaybackSession is { IsAfk: false };
    public bool CanPublishCamera => HasVoice && _media?.Video?.CanPublishCamera == true;
    public bool CanPublishScreen => HasVoice && _media?.CanPublishScreen == true;
    public bool HasSelectedScreenAudio => CanPublishScreenAudio && SelectedAudio?.SourceId is not null;
    public bool CanPublishScreenAudio => HasVoice && _media?.CanPublishScreenAudio == true;
    public bool CameraPublishing => _media?.Video?.IsCameraPublishing == true;
    public bool ScreenPublishing => _media?.Video?.IsScreenPublishing == true;
    public bool ScreenAudioPublishing => _media?.Video?.IsScreenAudioPublishing == true;
    public bool IsWatchingSelectedStream => SelectedStream is not null;
    public bool HasMultipleStreams => RemoteStreams.Count > 1;
    public bool HasNoStreams => RemoteStreams.Count == 0;
    public bool IsSelectedStreamPending => IsWatchingSelectedStream && ViewerImage is null;
    public bool IsSelectedScreen => SelectedStream?.Source == MediaTrackSource.Screen;
    public bool IsScreenSourceSelected => SelectedPublishSource?.Source == MediaTrackSource.Screen;

    public bool CanStartPublish => SelectedPublishSource is { } source && PublishSources.Contains(source) &&
                                   SelectedSourceAvailable &&
                                   (source.Source == MediaTrackSource.Camera
                                       ? CanPublishCamera
                                       : CanPublishScreen &&
                                         ScreenEncoding is { IsScreenQualityAllowed: true, SelectedStreamCodec: not null } &&
                                         IsSourceProfileAllowed);

    public TextValue SelectedStreamTitle => _viewing?.Stream is { } stream
        ? TextValue.Raw("{0} · {1}", stream.DisplayName, stream.SourceLabel)
        : string.Empty;

    public TextValue AudioHint =>
        TextValue.Resource(AudioSources.Count > 1 ? "VideoSafeAudioHint" : "VideoNoSafeAudio");

    public TextValue ErrorText { get => PresentationChangeTracker.StableText(ref field, DescribeError()); } = string.Empty;

    private TextValue DescribeError()
    {
        if (_unavailableScreenProfile is { } profile)
            return TextValue.Format(TextValue.Resource("VideoSourceResolutionUnavailable"), profile.SourceWidth,
                profile.SourceHeight, profile.Requested.Width, profile.Requested.Height);
        var code = _operationError ?? _media?.Video?.ErrorCode;
        switch (code)
        {
            case null when _media?.ScreenShareStopReason == "QualityLimitReduced":
                return TextValue.Resource("VideoQualityLimitReduced");
            case null:
                return string.Empty;
        }
        var key = $"VideoError_{code}";
        var text = TextValue.Resource(key);
        return text.Or("VideoError_Unavailable");
    }

    /// <summary>Creates a presenter scoped to the current voice admission and exact publication SID.</summary>
    public IVideoFramePresenter CreatePresenter(string id)
    {
        var session = _media?.PlaybackSession;
        var epoch = _presenters.Register(id, session);

        if (id.StartsWith("snapshot:", StringComparison.Ordinal))
        {
            var trackId = id[9..];
            return new VideoSnapshotPresenter(image =>
            {
                if (ClientCache.Shared.IsClearing || !IsCurrent()) return false;
                RefreshStreams();
                var tile = RemoteStreams.FirstOrDefault(item => item.TrackId == trackId);
                if (tile is null) return false;
                tile.SetSnapshot(image);
                return true;
            });
        }

        Bitmap? displayedImage = null;
        return new VideoFramePresenter(image =>
        {
            if (image is null)
            {
                // Retirement can outlive the selected track or admission. Detach only
                // this presenter's bitmap before it is disposed, without clearing a newer owner.
                if (displayedImage is null) return;
                if (ReferenceEquals(LocalCamera, displayedImage)) LocalCamera = null;
                if (ReferenceEquals(LocalScreen, displayedImage)) LocalScreen = null;
                if (ReferenceEquals(SelectedStreamImage, displayedImage)) SelectedStreamImage = null;
                foreach (var tile in RemoteStreams.Where(tile =>
                             tile.IsLocal && ReferenceEquals(tile.Image, displayedImage))) tile.Image = null;
                displayedImage = null;
                OnPropertyChanged(nameof(ViewerImage));
                NotifyStreamPending();
                return;
            }

            if (!IsCurrent()) return;
            displayedImage = image;
            switch (id)
            {
                case "local-camera":
                    LocalCamera = image;
                    break;
                case "local-screen":
                    LocalScreen = image;
                    break;
                case var _ when id.StartsWith("remote-video:", StringComparison.Ordinal):
                    if (_media?.Video is { SelectedVideoTarget: { } selection } video)
                        PresentRemoteFrame(id[13..], image, selection, video.RemoteTracks);
                    return;
            }

            if (id is "local-camera" or "local-screen")
            {
                var own = RemoteStreams.FirstOrDefault(item => item.TrackId == id);
                own?.Image = image;
            }

            OnPropertyChanged(nameof(ViewerImage));
            NotifyStreamPending();
        }, delay => _logger.Warning(
            "Video preview delay: Surface={Surface}, InputGapMs={InputGapMs}, QueueMs={QueueMs}, BitmapCopyMs={BitmapCopyMs}, UIWaitMs={UIWaitMs}, UIBindingsMs={UIBindingsMs}, DisplayGapMs={DisplayGapMs}, Gen2Collections={Gen2Collections}, Width={Width}, Height={Height}",
            id.StartsWith("remote-video:", StringComparison.Ordinal) ? "remote-video" : id,
            delay.InputGap.TotalMilliseconds, delay.Queue.TotalMilliseconds, delay.BitmapCopy.TotalMilliseconds,
            delay.UiWait.TotalMilliseconds, delay.UiBindings.TotalMilliseconds, delay.DisplayGap.TotalMilliseconds,
            delay.Gen2Collections, delay.Width, delay.Height));

        bool IsCurrent()
        {
            return !_disposed && SameSession(session, _media?.PlaybackSession) &&
                   _presenters.IsCurrent(id, epoch);
        }
    }

    public void Attach(GlobalMediaCoordinator media)
    {
        if (_disposed || ReferenceEquals(_media, media)) return;
        if (_media?.Video is { } previous) previous.Changed -= OnVideoChanged;
        if (_media is not null) _media.Changed -= OnMediaSoundStateChanged;
        ClearCatalog(true);
        _publishedScreen = null;
        _media = media;
        lock (_soundSync)
        {
            _videoSounds.InvalidateBaseline();
        }

        media.Changed += OnMediaSoundStateChanged;
        if (media.Video is { } video) video.Changed += OnVideoChanged;
        media.SetScreenAudioMuted(ScreenAudioMuted);
        media.SetScreenAudioGain((float)(ScreenAudioVolume / 100));
        media.SetScreenPlaybackGain((float)(ScreenPlaybackVolume / 100));
        RefreshPresentation();
        _ = ApplyVisibilityAsync();
    }

    internal void PresentRemoteFrame(string trackId, Bitmap image, MediaVideoTarget selection,
        IReadOnlyList<MediaRemoteTrack> tracks)
    {
        if (ViewerTrackId(selection, tracks) != trackId) return;
        if (SelectedStream?.TrackId != trackId) RefreshStreams();
        if (SelectedStream?.TrackId == trackId) SelectedStreamImage = image;
    }

    public void RefreshParticipants()
    {
        RefreshPresentation();
    }

    /// <summary>Pauses video while the window is hidden without discarding the selected stream or its audio.</summary>
    public void SetVideoVisible(bool visible)
    {
        if (_videoVisible == visible || _disposed) return;
        _videoVisible = visible;
        if (!ViewerVideoVisible || ViewerImage is null)
            StartViewerWatchdog(ViewerVideoVisible && !IsViewingOwnStream ? SelectedStream : null);
        UpdatePickerPreviews();
        UpdateCommands();
        _ = ApplyVisibilityAsync();
    }

    private bool _voiceRoomPreviewsRequested;
    private string[] _visibleThumbnailTracks = [];
    private long _visibilityRevision;
    private readonly Lock _visibilitySync = new();
    private CancellationTokenSource? _visibilityCancellation;

    internal void SetVisibleThumbnailTracks(string[] tracks)
    {
        _visibleThumbnailTracks = tracks;
        _ = ApplyVisibilityAsync();
    }

    internal void SetVoiceRoomPreviewsVisible(bool visible)
    {
        if (_disposed || _voiceRoomPreviewsRequested == visible) return;
        _voiceRoomPreviewsRequested = visible;
        _ = ApplyVisibilityAsync();
    }

    private async Task ApplyVisibilityAsync()
    {
        // A newer request includes all current visibility values. Skip requests still waiting for the gate.
        long revision;
        CancellationTokenSource visibility;
        lock (_visibilitySync)
        {
            if (_disposed) return;
            revision = Interlocked.Increment(ref _visibilityRevision);
            visibility = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _visibilityCancellation?.Cancel();
            _visibilityCancellation = visibility;
        }
        var token = visibility.Token;
        var ownsOperation = false;
        try
        {
            await _operations.WaitAsync(token).ConfigureAwait(false);
            ownsOperation = true;
            if (_media is null || revision != Volatile.Read(ref _visibilityRevision)) return;
            var displaySize = ViewerDisplaySize;

            var watching = IsWatchingSelectedStream;
            var voiceRoomPreviews = _voiceRoomPreviewsRequested && _videoVisible;
            var receptionEnabled = watching && ViewerVideoVisible && displaySize is not null;
            var thumbnails = IsViewerExpanded && _videoVisible ? _visibleThumbnailTracks : [];
            var clearSelection = !watching && !IsViewerEnded;
            bool IsCurrent() => revision == Volatile.Read(ref _visibilityRevision);
            await _media.SetVoiceRoomPreviewsVisibleAsync(voiceRoomPreviews, token).ConfigureAwait(false);
            if (!IsCurrent()) return;
            // Pause forwarding before clearing an invisible viewport, so null cannot briefly request the source layer.
            if (!receptionEnabled)
                await _media.SetVideoReceptionEnabledAsync(false, token).ConfigureAwait(false);
            if (!IsCurrent()) return;
            await _media.SetVideoDisplaySizeAsync(displaySize, token).ConfigureAwait(false);
            if (!IsCurrent()) return;
            await _media.SetVisibleThumbnailTracksAsync(thumbnails, token).ConfigureAwait(false);
            if (!IsCurrent()) return;
            if (clearSelection && _media.Video?.SelectedVideoTarget is not null)
                await _media.SelectVideoStreamAsync(null, token).ConfigureAwait(false);

            if (receptionEnabled && IsCurrent())
                await _media.SetVideoReceptionEnabledAsync(true, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception error)
        {
            _logger.Debug("Video visibility update failed: {ErrorType}", error.GetType().Name);
        }
        finally
        {
            if (ownsOperation) _operations.Release();
            lock (_visibilitySync)
            {
                if (ReferenceEquals(_visibilityCancellation, visibility)) _visibilityCancellation = null;
                visibility.Dispose();
            }
            if (!_disposed && revision == Volatile.Read(ref _visibilityRevision))
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (revision == Volatile.Read(ref _visibilityRevision)) RefreshPresentation();
                });
        }
    }

    private async Task StartPublishAsync(PublishSourceChoice source, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || !IsPublishPanelOpen || !ReferenceEquals(source, SelectedPublishSource) ||
            !CanStartPublish || _media is null || ScreenEncoding is not { } encoding) return;
        // The picker can survive a change to the CPU processing preference.
        RefreshScreenQuality();
        var session = _media.PlaybackSession;
        var quality = encoding.RequestedScreenQuality;
        var codec = encoding.SelectedStreamCodec?.Codec ?? MediaVideoCodec.Av1;
        var audio = GetSelectedAudioSource(source.Id);
        _previewsPaused = true;
        try
        {
            await StopPickerPreviewsAsync();
            cancellation.ThrowIfCancellationRequested();
            if (!IsPublishPanelOpen || !ReferenceEquals(source, SelectedPublishSource) ||
                !SameSession(session, _media.PlaybackSession)) return;
            quality = await PreflightSourceAsync(source, quality, encoding, codec, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!IsPublishPanelOpen || !ReferenceEquals(source, SelectedPublishSource) ||
                !SameSession(session, _media.PlaybackSession)) return;
            if (source.Source == MediaTrackSource.Camera) await _media.StartCameraAsync(source.Id, cancellation);
            else await _media.StartScreenAsync(source.Id, quality, audio, codec, cancellation);
            if (cancellation.IsCancellationRequested || !IsPublishPanelOpen ||
                !ReferenceEquals(source, SelectedPublishSource) ||
                !SameSession(session, _media.PlaybackSession))
            {
                // The user closed or replaced the picker while capture was starting; revoke that publication.
                try
                {
                    if (SameSession(session, _media.PlaybackSession))
                    {
                        if (source.Source == MediaTrackSource.Camera) await _media.StopCameraAsync(CancellationToken.None);
                        else await _media.StopScreenAsync(CancellationToken.None);
                    }
                }
                catch (Exception error)
                {
                    _logger.WriteSafeFailure(error, "VideoPublishCancellation");
                }

                return;
            }
            if (source.Source == MediaTrackSource.Screen) _publishedScreen = source.CaptureSource;
            IsPublishPanelOpen = false;
            RefreshStreams();
        }
        finally
        {
            _previewsPaused = false;
            UpdatePickerPreviews();
        }
    }

    private async Task RunAsync(Func<Task> operation, bool requiresVoice = true, bool stopPublication = false)
    {
        var room = _media?.PlaybackSession;
        var ownsTransition = false;
        var ownsOperation = false;
        try
        {
            // A queued preview must not block stopping a private share during room admission.
            // The coordinator still serializes capture commands with call teardown.
            var token = _lifetime.Token;
            if (!stopPublication || room?.ChannelId != Guid.Empty)
            {
                await _mediaTransitions.WaitAsync(token).ConfigureAwait(true);
                ownsTransition = true;
            }
            await _operations.WaitAsync(token).ConfigureAwait(true);
            ownsOperation = true;
            if (requiresVoice && (room is null || !SameSession(room, _media?.PlaybackSession))) return;
            Busy = true;
            _operationError = null;
            _unavailableScreenProfile = null;
            await operation().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _unavailableScreenProfile = error as ScreenCaptureProfileUnavailableException;
            _operationError = error is AppApiException api
                ? api.ServerCode ?? api.Code.ToString()
                : _media?.Video?.ErrorCode ?? error switch
                {
                    UnauthorizedAccessException => "Forbidden",
                    NotSupportedException => "UnsafeAudioRoute",
                    _ => "Unavailable"
                };
            _logger.WriteSafeFailure(error, "VideoOperation", instanceId: _media?.PlaybackSession?.Server.InstanceId,
                channelId: _media?.PlaybackSession?.ChannelId, sessionId: _media?.PlaybackSession?.SessionId);
        }
        finally
        {
            if (ownsTransition) _mediaTransitions.Release();
            if (ownsOperation)
            {
                Busy = false;
                RefreshPresentation();
                _operations.Release();
            }
        }
    }
}
