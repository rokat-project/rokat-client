using System.ComponentModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Rokat.Client.Core.Media;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Video;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Reconciles stream tiles and refreshes viewer, source and command presentation.</summary>
public sealed partial class VideoViewModel
{
    private RemoteStreamTileViewModel? _borrowedPreviewStream;

    private void OnVideoChanged()
    {
        if (_media is { } media) CaptureVideoSounds(media);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) RefreshPresentation();
        });
    }

    private TextValue ParticipantName(string identity)
    {
        if (_media?.PlaybackSession is { ChannelId: var channelId, ChannelName: var peer } && channelId == Guid.Empty)
            return peer;
        return _media?.Participants.FirstOrDefault(item => item.Identity == identity)?.DisplayName ??
               TextValue.Resource("UiMember");
    }

    private void RefreshStreams()
    {
        var session = _media?.PlaybackSession;
        if (!SameSession(_catalogSession, session))
        {
            ClearCatalog();
            if (IsPublishPanelOpen) IsPublishPanelOpen = false;
            ResetPublisherSources();
            _catalogSession = session;
        }

        var video = _media?.Video;
        // A reconnect can replace the picker and tiles while retaining the same screen request.
        if (video?.RequestedScreenQuality is null) _publishedScreen = null;
        var selection = video?.SelectedVideoTarget;
        var tracks = session is null ? [] : video?.RemoteStreams ?? [];
        var trackIds = tracks.Select(item => item.TrackId).ToHashSet(StringComparer.Ordinal);
        if (session is not null && CameraPublishing) trackIds.Add("local-camera");
        if (session is not null && ScreenPublishing) trackIds.Add("local-screen");
        foreach (var tile in RemoteStreams.Where(item => !trackIds.Contains(item.TrackId)).ToArray())
        {
            if (ReferenceEquals(SelectedStream, tile))
            {
                SelectedStreamImage = null;
                if (tile.IsLocal)
                {
                    SelectedStream = null;
                }
                else if (selection is { TrackId: null } && selection.ParticipantIdentity == tile.Identity &&
                         selection.Source == tile.Source && ViewerTrackId(selection, tracks) is null)
                {
                    // Keep the viewer's placement and close action while its
                    // explicitly chosen source reconnects with a new SID.
                    tile.Image = null;
                    continue;
                }
            }

            RemoteStreams.Remove(tile);
            tile.Dispose();
            _presenters.RemoveTrack(tile.TrackId);
        }

        foreach (var track in tracks)
        {
            if (track.Source is not ((MediaTrackSource.Camera or MediaTrackSource.Screen) and var source))
                continue;
            var tile = RemoteStreams.FirstOrDefault(item => item.TrackId == track.TrackId);
            if (tile is null)
            {
                tile = new RemoteStreamTileViewModel(track.TrackId, track.ParticipantIdentity, source,
                    ParticipantName(track.ParticipantIdentity));
                RemoteStreams.Add(tile);
            }

            tile.DisplayName = ParticipantName(tile.Identity);
        }

        foreach (var source in new[] { MediaTrackSource.Camera, MediaTrackSource.Screen })
        {
            var id = source == MediaTrackSource.Camera ? "local-camera" : "local-screen";
            if (!trackIds.Contains(id)) continue;
            var own = RemoteStreams.FirstOrDefault(item => item.TrackId == id);
            if (own is null)
            {
                own = new RemoteStreamTileViewModel(id,
                    _media!.Participants.FirstOrDefault(item => item.SessionId == session!.SessionId)?.Identity ??
                    string.Empty,
                    source, TextValue.Resource("VideoOwnStream"), true);
                RemoteStreams.Add(own);
            }

            own.DisplayName = TextValue.Resource("VideoOwnStream");
            if (own.IsScreen) own.UpdateLocalScreenSource(video?.ScreenSourceId, _publishedScreen);
            own.Image = source == MediaTrackSource.Camera ? LocalCamera : LocalScreen;
        }

        ReconcileRemoteViewer(selection, tracks);

        RefreshViewerPresentation();
        OnPropertyChanged(nameof(HasNoStreams));
        OnPropertyChanged(nameof(HasMultipleStreams));
        OnPropertyChanged(nameof(SelectedStreamTitle));
        NotifyCallScreenAvailability();
    }

    private void ClearCatalog(bool invalidateAllPresenters = false)
    {
        SelectedStream = null;
        SelectedStreamImage = null;
        foreach (var tile in RemoteStreams) tile.Dispose();
        RemoteStreams.Clear();
        _presenters.RetireSessions(session => invalidateAllPresenters || !SameSession(session, _media?.PlaybackSession));
    }

    private void RefreshPresentation()
    {
        if (_disposed) return;
        RefreshVideoSounds();
        RefreshScreenQuality();
        RefreshStreams();
        if (!HasVoice)
        {
            LocalCamera = null;
            LocalScreen = null;
            IsPublishPanelOpen = false;
        }

        RefreshPublisherContext();
        foreach (var propertyName in _presentationChanges.ChangedProperties(this, PresentationProperties))
            OnPropertyChanged(propertyName);

        NotifyStreamPending();
        UpdateCommands();
    }

    private static bool SameSession(CurrentVoiceSession? first, CurrentVoiceSession? second)
    {
        return first is null
            ? second is null
            : second is not null && first.Server == second.Server && first.ChannelId == second.ChannelId &&
              first.SessionId == second.SessionId && first.RoomId == second.RoomId;
    }

    private void UpdateCommands()
    {
        foreach (var command in new[]
                 {
                     RefreshSourcesCommand, StartPublishCommand, StopCameraCommand,
                     StopScreenCommand, StartScreenAudioCommand, StopScreenAudioCommand, OpenStreamCommand,
                     StopWatchingCommand, OpenPublishPanelCommand
                 }) command.NotifyCanExecuteChanged();
        StopViewedPublicationCommand.NotifyCanExecuteChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SelectedCamera) or nameof(SelectedAudio) or nameof(SelectedScreen):
                UpdateCommands();
                break;
            case nameof(SelectedNativeSize):
                RefreshScreenQuality();
                break;
        }

        base.OnPropertyChanged(e);
    }

    partial void OnSelectedPublishSourceChanged(PublishSourceChoice? value)
    {
        _selectedSourceGone = false;
        foreach (var source in PublishSources) source.IsSelected = ReferenceEquals(source, value);
        if (value?.Source == MediaTrackSource.Camera) SelectedCamera = value.CaptureSource;
        else if (value is not null) SelectedScreen = value.CaptureSource;

        RemoveOtherScreenAudioChoices();
        if (IsPublishPanelOpen) _ = RefreshAudioSourcesAsync();
        UpdateCommands();
        UpdateSourceAvailability();
        UpdatePickerPreviews();
    }

    private void OnSelectedStreamChanged(RemoteStreamTileViewModel? value)
    {
        foreach (var stream in RemoteStreams) stream.IsSelected = ReferenceEquals(stream, value);
        if (_viewing is null) IsViewerFullscreen = false;
        StartViewerWatchdog(ViewerVideoVisible && value?.IsLocal != true ? value : null);
        SelectedStreamImage = null;
        UpdateBorrowedVoicePreview(value);

        NotifyStreamPending();
        UpdateCommands();
        RefreshViewerPresentation();
        if (_viewing is null && !_disposed) _ = ApplyVisibilityAsync();
    }

    partial void OnSelectedStreamImageChanged(Bitmap? value)
    {
        UpdateBorrowedVoicePreview(SelectedStream);
        if (value is not null)
        {
            _viewerWatchdog?.Cancel();
            if (_viewing is { IsEnded: false } viewing)
            {
                viewing.HasPresentedFrame = true;
                viewing.IsRecovering = false;
            }
        }
        NotifyStreamPending();
    }

    private void UpdateBorrowedVoicePreview(RemoteStreamTileViewModel? selected)
    {
        var target = selected is { IsLocal: false, IsScreen: true } ? selected : null;
        if (ReferenceEquals(_borrowedPreviewStream, target))
        {
            target?.SetBorrowedPreviewImage(SelectedStreamImage);
            return;
        }

        if (_borrowedPreviewStream is { } previous)
            previous.SetBorrowedPreviewImage(null);

        _borrowedPreviewStream = target;
        _borrowedPreviewStream?.SetBorrowedPreviewImage(SelectedStreamImage);
    }

    private void NotifyStreamPending()
    {
        var pending = IsSelectedStreamPending;
        if (_notifiedStreamPending != pending)
        {
            _notifiedStreamPending = pending;
            OnPropertyChanged(nameof(IsSelectedStreamPending));
        }

        var status = CurrentViewerStatus;
        if (_notifiedViewerStatus == status) return;
        _notifiedViewerStatus = status;
        OnPropertyChanged(nameof(HasViewerStatus));
        OnPropertyChanged(nameof(ViewerStatusText));
    }

    partial void OnScreenAudioMutedChanged(bool value)
    {
        _media?.SetScreenAudioMuted(value);
    }

    partial void OnScreenAudioVolumeChanged(double value)
    {
        _media?.SetScreenAudioGain((float)(value / 100));
    }

    partial void OnScreenPlaybackVolumeChanged(double value)
    {
        _media?.SetScreenPlaybackGain((float)(value / 100));
    }
}
