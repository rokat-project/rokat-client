using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Video;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Keeps one explicit viewer alive across the workspace, corner preview and independent desktop window.</summary>
public sealed partial class VideoViewModel
{
    private StreamViewingState? _viewing;
    private CancellationTokenSource? _openingViewer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetachedFullscreen), nameof(IsAnyViewerFullscreen), nameof(ViewerFullscreenLabel))]
    private partial bool IsDetachedFullscreenState { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewerFullscreenLabel), nameof(IsAnyViewerFullscreen))]
    public partial bool IsViewerFullscreen { get; private set; }

    public bool IsAnyViewerFullscreen => IsViewerFullscreen || IsDetachedFullscreen;

    public TextValue ViewerFullscreenLabel => TextValue.Resource(IsAnyViewerFullscreen
        ? "UiExitFullScreen"
        : "UiFullScreen");

    [RelayCommand(CanExecute = nameof(IsWatchingSelectedStream))]
    private void ToggleViewerFullscreen()
    {
        if (IsViewerDetached)
        {
            ViewerFullscreenRequested?.Invoke();
        }
        else
        {
            if (!IsViewerExpanded) ExpandViewer();
            IsViewerFullscreen = !IsViewerFullscreen;
        }
    }

    private bool _detachedVideoVisible;
    private readonly ViewerSurfaceDemand _surfaceDemand = new();
    internal MediaVideoDisplaySize? ViewerDisplaySize => _surfaceDemand.Size;

    public event Action? ViewerExpandRequested;
    public event Action? ViewerFullscreenRequested;
    public event Action? ViewerReturned;

    private StreamViewerPlacement ViewerPlacement
    {
        get => _viewing?.Placement ?? StreamViewerPlacement.Expanded;
        set
        {
            if (_viewing is not { } viewing || viewing.Placement == value) return;
            viewing.Placement = value;
            if (value != StreamViewerPlacement.Expanded) IsViewerFullscreen = false;
            RefreshViewerPresentation();
            _ = ApplyVisibilityAsync();
        }
    }

    public RemoteStreamTileViewModel? SelectedStream
    {
        get => _viewing is { IsEnded: false } viewing ? viewing.Stream : null;
        private set
        {
            if (ReferenceEquals(SelectedStream, value) && (value is not null || _viewing is null)) return;
            if (value is null) _viewing = null;
            else if (_viewing is { } viewing)
            {
                viewing.IsEnded = false;
                viewing.Stream = value;
            }
            else _viewing = new StreamViewingState(value)
            {
                Placement = IsRemoteCallScreen(value) ? StreamViewerPlacement.Minimized : StreamViewerPlacement.Expanded
            };
            NotifyViewerSelectionChanged(value);
        }
    }

    private void NotifyViewerSelectionChanged(RemoteStreamTileViewModel? value)
    {
        OnSelectedStreamChanged(value);
        OnPropertyChanged(nameof(SelectedStream));
        OnPropertyChanged(nameof(IsWatchingSelectedStream));
        OnPropertyChanged(nameof(IsSelectedScreen));
        OnPropertyChanged(nameof(IsViewingCallScreen));
    }

    public bool IsViewerExpanded => _viewing is not null && ViewerPlacement == StreamViewerPlacement.Expanded;
    public bool IsViewerMinimized => _viewing is not null && ViewerPlacement == StreamViewerPlacement.Minimized;
    public bool IsViewerDetached => _viewing is not null && ViewerPlacement == StreamViewerPlacement.Detached;
    public bool IsDetachedFullscreen => IsViewerDetached && IsDetachedFullscreenState;
    public bool IsViewerEnded => _viewing?.IsEnded == true;
    public bool CanMinimizeViewer => IsWatchingSelectedStream && IsViewerExpanded;
    public bool CanExpandViewer => IsWatchingSelectedStream && IsViewerMinimized;
    public bool CanReturnViewer => IsWatchingSelectedStream && IsViewerDetached;
    public bool ShowViewerFullscreenAction => IsWatchingSelectedStream && !IsViewerMinimized;
    public bool IsViewingOwnStream => SelectedStream?.IsLocal == true;
    public bool CanControlPlayback => IsSelectedScreen && !IsViewingOwnStream;
    public bool ShowStopViewedPublication => IsViewingOwnStream && !IsViewerMinimized;
    private bool ViewerVideoVisible => IsViewerDetached ? _detachedVideoVisible : _videoVisible;

    public Bitmap? ViewerImage => SelectedStream is { IsLocal: true } stream
        ? stream.Source == MediaTrackSource.Camera ? LocalCamera : LocalScreen
        : SelectedStreamImage;

    public TextValue ViewerCloseLabel => TextValue.Resource(IsViewerEnded ? "UiClose" : "VideoStopWatching");

    /// <summary>Reveals the conversation even when the expanded viewer shows an end-of-stream notice.</summary>
    internal void MinimizeExpandedViewer()
    {
        if (IsViewerExpanded) MinimizeViewer();
    }

    [RelayCommand(CanExecute = nameof(IsWatchingSelectedStream))]
    private void MinimizeViewer()
    {
        ViewerPlacement = StreamViewerPlacement.Minimized;
    }

    [RelayCommand(CanExecute = nameof(IsWatchingSelectedStream))]
    private void ExpandViewer()
    {
        if (IsViewerDetached)
        {
            ViewerFullscreenRequested?.Invoke();
            return;
        }

        ViewerPlacement = StreamViewerPlacement.Expanded;
        ViewerExpandRequested?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDetachViewer))]
    private void DetachViewer()
    {
        if (_viewing is not { } viewing) return;
        viewing.ReturnPlacement = ViewerPlacement;
        ViewerPlacement = StreamViewerPlacement.Detached;
    }

    private bool CanExecuteDetachViewer()
    {
        return IsWatchingSelectedStream && !IsViewerDetached;
    }

    [RelayCommand(CanExecute = nameof(IsViewerDetached))]
    private void ReturnViewer()
    {
        if (_viewing is not { } viewing) return;
        ViewerPlacement = viewing.ReturnPlacement;
        if (IsViewerExpanded) ViewerExpandRequested?.Invoke();
        ViewerReturned?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteStopViewedPublication))]
    private Task StopViewedPublicationAsync()
    {
        return RunAsync(async () =>
        {
            if (SelectedStream is not { IsLocal: true } stream || _media is null) return;
            if (stream.Source == MediaTrackSource.Camera) await _media.StopCameraAsync(_lifetime.Token);
            else await _media.StopScreenAsync(_lifetime.Token);
        }, stopPublication: true);
    }

    private bool CanExecuteStopViewedPublication()
    {
        return IsViewingOwnStream && !Busy;
    }

    /// <summary>Tracks the independent window, so minimizing the main workspace cannot pause its video.</summary>
    public void SetDetachedVideoVisible(bool visible)
    {
        if (_detachedVideoVisible == visible || _disposed) return;
        _detachedVideoVisible = visible;
        StartViewerWatchdog(ViewerVideoVisible && !IsViewingOwnStream ? SelectedStream : null);
        _ = ApplyVisibilityAsync();
    }

    /// <summary>Reflects the actual external window state without changing the remembered in-app placement.</summary>
    public void SetDetachedFullscreen(bool fullscreen)
    {
        if (IsDetachedFullscreenState == fullscreen) return;
        IsDetachedFullscreenState = fullscreen;
    }

    /// <summary>Combines visible surface demands across viewer windows.</summary>
    public void ReportViewerSurface(long surfaceId, MediaVideoDisplaySize? displaySize)
    {
        if (!_disposed) _surfaceDemand.Report(surfaceId, displaySize, () => { if (!_disposed) _ = ApplyVisibilityAsync(); });
    }

    private async Task OpenViewerAsync(RemoteStreamTileViewModel tile, StreamViewerPlacement placement = StreamViewerPlacement.Expanded)
    {
        if (_media is not { } media || !RemoteStreams.Contains(tile)) return;
        var previous = SelectedStream;
        var previousPlacement = ViewerPlacement;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _openingViewer = opening;
        try
        {
            if (_viewing is { } viewing && !ReferenceEquals(previous, tile))
            {
                viewing.HasPresentedFrame = false;
                viewing.IsRecovering = false;
            }
            // Show the waiting state while the transport drains any in-flight preview acknowledgement.
            SelectedStream = tile;
            ViewerPlacement = placement;
            if (placement == StreamViewerPlacement.Expanded) ViewerExpandRequested?.Invoke();
            await media.SelectVideoStreamAsync(tile.IsLocal ? null : tile.TrackId, opening.Token);
        }
        catch
        {
            if (ReferenceEquals(SelectedStream, tile))
            {
                SelectedStream = previous is not null && RemoteStreams.Contains(previous) ? previous : null;
                ViewerPlacement = previousPlacement;
            }
            throw;
        }
        finally
        {
            _openingViewer = null;
            // Time only the wait for the first frame, including when restoring the previous stream.
            StartViewerWatchdog(ViewerVideoVisible && SelectedStreamImage is null ? SelectedStream : null);
        }

        if (!ReferenceEquals(SelectedStream, tile) || !RemoteStreams.Contains(tile)) return;
        WatchScreenForSounds(tile is { IsLocal: false, Source: MediaTrackSource.Screen } ? tile.Identity : null);
        await media.SetVideoCatalogVisibleAsync(false, _lifetime.Token);
        _ = ApplyVisibilityAsync();
    }

    private void RefreshViewerPresentation()
    {
        foreach (var property in new[]
                 {
                     nameof(IsViewerExpanded), nameof(IsViewerMinimized), nameof(IsViewerDetached),
                     nameof(IsDetachedFullscreen), nameof(CanMinimizeViewer), nameof(CanExpandViewer),
                     nameof(CanReturnViewer), nameof(ShowViewerFullscreenAction), nameof(IsViewerEnded),
                     nameof(ViewerCloseLabel), nameof(IsViewingOwnStream), nameof(CanControlPlayback),
                     nameof(ShowStopViewedPublication), nameof(ViewerImage),
                     nameof(IsAnyViewerFullscreen), nameof(ViewerFullscreenLabel), nameof(SelectedStreamTitle)
                 }) OnPropertyChanged(property);
        NotifyStreamPending();
        ToggleViewerFullscreenCommand.NotifyCanExecuteChanged();
        MinimizeViewerCommand.NotifyCanExecuteChanged();
        ExpandViewerCommand.NotifyCanExecuteChanged();
        DetachViewerCommand.NotifyCanExecuteChanged();
        ReturnViewerCommand.NotifyCanExecuteChanged();
        StopViewedPublicationCommand.NotifyCanExecuteChanged();
        StopWatchingCommand.NotifyCanExecuteChanged();
    }
}
