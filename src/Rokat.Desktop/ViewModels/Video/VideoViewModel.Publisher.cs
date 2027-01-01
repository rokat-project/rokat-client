using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Media;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Video;
using Rokat.Desktop.Services.Cache;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;
using Rokat.Media.Video;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Scopes local previews and source preflight to the opened publisher, current room, viewport and publication rights.</summary>
public sealed partial class VideoViewModel
{
    private readonly Func<MediaTrackSource, IVideoCapture>? _previewCaptureFactory;
    private LocalCapturePreviewCoordinator? _pickerPreviews;
    private Task _previewRetirement = Task.CompletedTask;
    private CancellationTokenSource? _publisherCancellation;
    private CancellationTokenSource? _sourceCheckCancellation;
    private DispatcherTimer? _sourceRefreshTimer;
    private CurrentVoiceSession? _publisherContext;
    private bool _publisherCameraAllowed;
    private bool _publisherScreenAllowed;
    private bool _previewsPaused;
    private bool _refreshingPicker;
    private int _sourceRefreshFailureLogged;
    private bool _reconcilingPicker;
    private bool _selectedSourceGone;
    private bool _selectedSourceAvailable;
    private bool _sourceCheckPending;
    private string? _sourceCheckError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSourceProfileAllowed), nameof(SourceChoiceError), nameof(CanStartPublish))]
    private partial ScreenCaptureSourceInfo? SelectedNativeSize { get; set; }

    private IReadOnlyDictionary<string, PublishSourceChoice> _previewTiles =
        new Dictionary<string, PublishSourceChoice>();

    private CancellationTokenSource? _viewerWatchdog;
    private long _previewEpoch;

    [ObservableProperty] public partial int SelectedSourceTab { get; set; }

    partial void OnSelectedSourceTabChanged(int value)
    {
        var selected = SelectedPublishSource;
        if (selected is not null && (selected.Source == MediaTrackSource.Camera ? value != 2 :
                selected.Id.StartsWith("window:", StringComparison.Ordinal) ? value != 0 : value != 1))
            SelectedPublishSource = null;
        UpdatePickerPreviews();
        if (value == 2 && IsPublishPanelOpen) _sourceRequests.LastCameraDiscovery = null;
    }

    public bool PublisherAvailable =>
        HasVoice && (CanPublishCamera || CanPublishScreen || CameraPublishing || ScreenPublishing);

    private bool Publishing => CameraPublishing || ScreenPublishing;

    public TextValue PublisherLabel =>
        TextValue.Resource(Publishing ? "VideoPublisherActive" : "VideoPublisherAvailable");

    public bool ApplicationsEmpty => ApplicationSources.Count == 0;
    public bool DisplaysEmpty => DisplaySources.Count == 0;
    public bool CamerasEmpty => CameraSources.Count == 0;
    public bool SelectedSourceAvailable => _previewCaptureFactory is null || _selectedSourceAvailable;

    public bool IsSourceProfileAllowed => SelectedPublishSource?.Source != MediaTrackSource.Screen ||
                                          SelectedNativeSize is null ||
                                          SelectedNativeSize.IsWindow ||
                                          (ScreenEncoding?.RequestedScreenQuality is { } quality &&
                                           quality.Width <= SelectedNativeSize.Width &&
                                           quality.Height <= SelectedNativeSize.Height);

    public TextValue SourceChoiceError => _selectedSourceGone
        ? TextValue.Resource("VideoSourceGone")
        : _sourceCheckPending
            ? TextValue.Resource("VideoSourceProfilePending")
            : _sourceCheckError is { } error
                ? TextValue.Resource(error)
                : !IsSourceProfileAllowed && SelectedNativeSize is { } size &&
                  ScreenEncoding?.RequestedScreenQuality is { } quality
                    ? TextValue.Format(TextValue.Resource("VideoSourceResolutionUnavailable"), size.Width, size.Height,
                        quality.Width, quality.Height)
                    : string.Empty;

    /// <summary>Opens one explicit publication of a participant already admitted to the current voice room.</summary>
    public Task WatchParticipantStreamAsync(string identity, MediaTrackSource source, string? trackId = null)
    {
        return RunAsync(async () =>
        {
            var tile = RemoteStreams.FirstOrDefault(item => item.Source == source &&
                                                            (trackId is null
                                                                ? item.Identity == identity
                                                                : item.TrackId == trackId));
            if (tile is null || _media is null) return;
            await OpenViewerAsync(tile);
        });
    }

    private void StartViewerWatchdog(RemoteStreamTileViewModel? stream)
    {
        _viewerWatchdog?.Cancel();
        _viewerWatchdog?.Dispose();
        _viewerWatchdog = null;
        if (stream is null || stream.IsLocal || _disposed || _openingViewer is not null) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _viewerWatchdog = request;
        _ = ObserveFirstViewerFrameAsync(stream.TrackId, _media?.PlaybackSession, request.Token);
    }

    private async Task ObserveFirstViewerFrameAsync(string trackId, CurrentVoiceSession? room,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_disposed || !ViewerVideoVisible || cancellationToken.IsCancellationRequested ||
                    SelectedStream?.TrackId != trackId || SelectedStreamImage is not null ||
                    !SameSession(room, _media?.PlaybackSession)) return;
                await RunAsync(async () =>
                {
                    if (cancellationToken.IsCancellationRequested || SelectedStream?.TrackId != trackId ||
                        SelectedStreamImage is not null ||
                        !SameSession(room, _media?.PlaybackSession)) return;
                    SelectedStream = null;
                    await _media!.SelectVideoStreamAsync(null, _lifetime.Token);
                    await _media.SetVideoCatalogVisibleAsync(false, _lifetime.Token);
                    _operationError = "VideoUnavailable";
                });
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _logger.Debug("Video first-frame timeout cleanup failed: {ErrorType}", error.GetType().Name);
        }
    }

    partial void OnIsPublishPanelOpenChanged(bool value)
    {
        _publisherCancellation?.Cancel();
        _publisherCancellation?.Dispose();
        _publisherCancellation = value ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token) : null;
        _sourceRequests.LastCameraDiscovery = null;
        _sourceCheckCancellation?.Cancel();
        Interlocked.Increment(ref _sourceVersion);
        if (value)
        {
            _publisherContext = _media?.PlaybackSession;
            _publisherCameraAllowed = CanPublishCamera;
            _publisherScreenAllowed = CanPublishScreen;
            SelectAvailableSourceTab();
            RefreshScreenQuality();
            ScreenEncoding?.SelectDefaultCodec();
            var timer = _sourceRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += OnSourceRefreshTick;
            timer.Start();
            UpdateSourceAvailability();
        }
        else
        {
            if (_sourceRefreshTimer is { } timer)
            {
                timer.Stop();
                timer.Tick -= OnSourceRefreshTick;
            }

            _sourceRefreshTimer = null;
            _publisherContext = null;
        }

        UpdatePickerPreviews();
    }

    private void OnSourceRefreshTick(object? sender, EventArgs _) =>
        UiEvent.Observe(RefreshVisibleSourcesAsync());

    private async Task RefreshVisibleSourcesAsync()
    {
        if (_refreshingPicker || !IsPublishPanelOpen || !_videoVisible || Busy || _disposed) return;
        _refreshingPicker = true;
        var session = _media?.PlaybackSession;
        var request = _publisherCancellation;
        try
        {
            await RefreshSourcesAsync(SelectedSourceTab == 2 || _sourceRequests.LastCameraDiscovery is not { } last ||
                                      Stopwatch.GetElapsedTime(last) >= VideoSourceRequests.CameraPollingFallback);
            if (request?.IsCancellationRequested == false && SameSession(session, _media?.PlaybackSession) &&
                Volatile.Read(ref _sourceRefreshFailureLogged) != 0)
                Interlocked.Exchange(ref _sourceRefreshFailureLogged, 0);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            if (request?.IsCancellationRequested == false && SameSession(session, _media?.PlaybackSession) &&
                Interlocked.Exchange(ref _sourceRefreshFailureLogged, 1) == 0)
                _logger.WriteSafeFailure(error, "Video.PublisherSourceDiscovery", stage: "VideoSources");
        }
        finally
        {
            _refreshingPicker = false;
        }
    }

    private void RefreshPublisherContext()
    {
        if (!IsPublishPanelOpen) return;
        if (!SameSession(_publisherContext, _media?.PlaybackSession))
        {
            IsPublishPanelOpen = false;
            return;
        }

        if (_publisherCameraAllowed == CanPublishCamera && _publisherScreenAllowed == CanPublishScreen) return;
        _publisherCameraAllowed = CanPublishCamera;
        _publisherScreenAllowed = CanPublishScreen;
        SelectAvailableSourceTab();
        _sourceCheckCancellation?.Cancel();
        UpdateSourceAvailability();
        UpdatePickerPreviews();
        if (!PublisherAvailable) IsPublishPanelOpen = false;
    }

    private void ResetPublisherSources()
    {
        SelectedPublishSource = null;
        SelectedAudio = null;
        SelectedScreen = null;
        SelectedCamera = null;
        Cameras.Clear();
        Screens.Clear();
        PublishSources.Clear();
        ApplicationSources.Clear();
        DisplaySources.Clear();
        CameraSources.Clear();
        AudioSources.Clear();
        _selectedSourceGone = false;
        _sourceCheckError = null;
        _operationError = null;
        _unavailableScreenProfile = null;
    }

    private void SelectAvailableSourceTab()
    {
        if (CanPublishCamera && !CanPublishScreen) SelectedSourceTab = 2;
        else if (CanPublishScreen && !CanPublishCamera && SelectedSourceTab == 2) SelectedSourceTab = 0;
    }

    private void UpdateSourceAvailability()
    {
        _sourceCheckCancellation?.Cancel();
        _sourceCheckCancellation?.Dispose();
        _sourceCheckCancellation = null;
        SelectedNativeSize = null;
        _sourceCheckError = null;
        _selectedSourceAvailable = false;
        _sourceCheckPending = false;
        if (SelectedPublishSource is not { } source || !IsPublishPanelOpen || _previewCaptureFactory is null ||
            (source.Source == MediaTrackSource.Camera ? !CanPublishCamera : !CanPublishScreen))
        {
            SourceAvailabilityChanged();
            return;
        }

        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _publisherCancellation!.Token);
        request.CancelAfter(TimeSpan.FromSeconds(8));
        _sourceCheckCancellation = request;
        _sourceCheckPending = true;
        SourceAvailabilityChanged();
        _ = CheckSourceAsync(source, request);
    }

    private async Task CheckSourceAsync(PublishSourceChoice source, CancellationTokenSource request)
    {
        ScreenCaptureSourceInfo? size = null;
        string? error = null;
        try
        {
            await using var capture = await Task.Run(() => _previewCaptureFactory!(source.Source), request.Token);
            if (capture is ICaptureCapabilityProvider { Capability.Support: not CaptureSupport.Supported })
                throw new PlatformNotSupportedException();
            var sources = await capture.GetSourcesAsync(request.Token).ConfigureAwait(false);
            if (sources.All(item => item.Id != source.Id)) throw new VideoCaptureSourceClosedException();
            if (capture is IScreenCaptureSourceInfo info)
                size = await info.GetSourceInfoAsync(source.Id, request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested ||
                                                 _publisherCancellation?.IsCancellationRequested != false ||
                                                 !ReferenceEquals(request, _sourceCheckCancellation))
        {
            return;
        }
        catch (OperationCanceledException)
        {
            error = "VideoCaptureCheckingFailed";
        }
        catch (VideoCaptureSourceClosedException)
        {
            error = "VideoSourceGone";
        }
        catch (PlatformNotSupportedException)
        {
            error = "VideoSourceUnsupported";
        }
        catch (Exception exception)
        {
            error = "VideoCaptureCheckingFailed";
            ClientFailureDiagnostics.Record(exception, "Video.SourceCheck",
                stage: source.Source.ToString(), failureCode: error);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || !IsPublishPanelOpen || !ReferenceEquals(source, SelectedPublishSource) ||
                !ReferenceEquals(request, _sourceCheckCancellation)) return;
            SelectedNativeSize = size;
            _selectedSourceAvailable = error is null;
            _sourceCheckPending = false;
            _sourceCheckError = error;
            SourceAvailabilityChanged();
        });
    }

    private async Task<ScreenShareQualityDto> PreflightSourceAsync(PublishSourceChoice source,
        ScreenShareQualityDto quality,
        ScreenEncodingViewModel encoding, MediaVideoCodec codec, CancellationToken cancellationToken)
    {
        if (_previewCaptureFactory is null) return quality;
        await using var capture = await Task.Run(() => _previewCaptureFactory(source.Source), cancellationToken);
        if (capture is ICaptureCapabilityProvider { Capability.Support: not CaptureSupport.Supported })
            throw new PlatformNotSupportedException();
        var sources = await capture.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        if (sources.All(item => item.Id != source.Id)) throw new VideoCaptureSourceClosedException();
        if (source.Source == MediaTrackSource.Screen && capture is IScreenCaptureSourceInfo info)
        {
            var size = await info.GetSourceInfoAsync(source.Id, cancellationToken).ConfigureAwait(false);
            quality = encoding.CreateScreenQuality(size, codec);
        }

        if (source.Source == MediaTrackSource.Screen && capture is IScreenCaptureProfileControl profile)
            await profile.ConfigureAsync(source.Id,
                    new MediaVideoFormat(quality.Width, quality.Height, quality.FramesPerSecond, quality.BitrateKbps, codec),
                    cancellationToken)
                .ConfigureAwait(false);
        return quality;
    }

    private void SourceAvailabilityChanged()
    {
        foreach (var property in new[]
                 {
                     nameof(SelectedSourceAvailable), nameof(IsSourceProfileAllowed), nameof(SourceChoiceError),
                     nameof(CanStartPublish)
                 })
            OnPropertyChanged(property);
        StartPublishCommand.NotifyCanExecuteChanged();
    }

    private void UpdatePickerPreviews()
    {
        if (_reconcilingPicker) return;
        if (_disposed || ClientCache.Shared.IsClearing || !IsPublishPanelOpen || !_videoVisible || _previewsPaused ||
            !HasVoice || _previewCaptureFactory is null)
        {
            _ = StopPickerPreviewsAsync();
            return;
        }

        if (!_previewRetirement.IsCompleted)
        {
            _ = RestartAfterRetirementAsync();
            return;
        }

        var visible = PublishSources.Where(source => IsPickerPreviewRequested(source) &&
                                                     (source.Source == MediaTrackSource.Camera
                                                         ? CanPublishCamera
                                                         : CanPublishScreen)).ToArray();
        if (visible.Length == 0)
        {
            _ = StopPickerPreviewsAsync();
            return;
        }

        Volatile.Write(ref _previewTiles, PublishSources.ToDictionary(source => source.Id, StringComparer.Ordinal));
        var epoch = Interlocked.Read(ref _previewEpoch);
        _pickerPreviews ??= new LocalCapturePreviewCoordinator(_previewCaptureFactory, id =>
        {
            var tile = Volatile.Read(ref _previewTiles)[id];
            Bitmap? displayed = null;
            return new VideoFramePresenter(bitmap =>
            {
                if (bitmap is null)
                {
                    if (ReferenceEquals(tile.Image, displayed)) tile.Image = null;
                    displayed = null;
                    return;
                }

                if (_disposed || epoch != Interlocked.Read(ref _previewEpoch) || !PublishSources.Contains(tile) ||
                    !IsPublishPanelOpen || !_videoVisible || !IsPickerPreviewRequested(tile)) return;
                displayed = bitmap;
                tile.Image = bitmap;
            });
        }, state => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsPublishPanelOpen || epoch != Interlocked.Read(ref _previewEpoch)) return;
            var tile = PublishSources.FirstOrDefault(item => item.Id == state.Id);
            if (tile is null) return;
            tile.PreviewUnavailable = state.Unavailable;
        }));
        _pickerPreviews.SetSources(visible.Select(source =>
            new LocalCapturePreviewSource(source.Id, source.Source, source.IsSelected)));
    }

    private async Task RestartAfterRetirementAsync()
    {
        try
        {
            await _previewRetirement;
        }
        catch (Exception error)
        {
            _logger.Debug("Publisher preview cleanup failed: {ErrorType}", error.GetType().Name);
        }

        if (!_disposed) await Dispatcher.UIThread.InvokeAsync(UpdatePickerPreviews);
    }

    private Task StopPickerPreviewsAsync()
    {
        var previews = _pickerPreviews;
        _pickerPreviews = null;
        if (previews is null) return _previewRetirement;
        Interlocked.Increment(ref _previewEpoch);
        _previewRetirement = previews.DisposeAsync().AsTask();
        return _previewRetirement;
    }
}
