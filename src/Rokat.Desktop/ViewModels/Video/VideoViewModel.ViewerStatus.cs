using Rokat.Desktop.Localization;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Projects the chosen publication and its recovery or end into the current viewer surface.</summary>
public sealed partial class VideoViewModel
{
    private enum ViewerStatus { None, Waiting, Reconnecting, Ended }

    private ViewerStatus CurrentViewerStatus => IsViewerEnded ? ViewerStatus.Ended :
        !IsSelectedStreamPending ? ViewerStatus.None :
        _viewing is { IsRecovering: true } ? ViewerStatus.Reconnecting :
        _viewing is { HasPresentedFrame: true } ? ViewerStatus.None : ViewerStatus.Waiting;

    public bool HasViewerStatus => CurrentViewerStatus != ViewerStatus.None;

    public TextValue ViewerStatusText => CurrentViewerStatus switch
    {
        ViewerStatus.Waiting => TextValue.Resource("VideoSelectedStreamWaiting"),
        ViewerStatus.Reconnecting => TextValue.Resource("UiReconnecting"),
        ViewerStatus.Ended => TextValue.Resource("VideoSelectedStreamEnded"),
        _ => string.Empty
    };

    // Cameras follow the participant. A screen must wait for the coordinator to bind its exact publication.
    private static string? ViewerTrackId(MediaVideoTarget selection, IReadOnlyList<MediaRemoteTrack> tracks) =>
        selection.Source == MediaTrackSource.Camera ? selection.FindTrackId(tracks) : selection.TrackId;

    internal void ReconcileRemoteViewer(MediaVideoTarget? selection, IReadOnlyList<MediaRemoteTrack> tracks)
    {
        if (_openingViewer is not null || _viewing is not { IsEnded: false, Stream.IsLocal: false } viewing) return;
        var previous = viewing.Stream;
        if (selection is null)
        {
            // Session replacement clears the catalog earlier. With the same session,
            // a cleared selection and a removed publication confirm this source ended.
            if (RemoteStreams.Contains(previous))
            {
                SelectedStream = null;
            }
            else
            {
                viewing.IsEnded = true;
                WatchScreenForSounds(null);
                NotifyViewerSelectionChanged(null);
            }

            return;
        }

        if (selection.ParticipantIdentity != previous.Identity || selection.Source != previous.Source) return;
        var trackId = ViewerTrackId(selection, tracks);
        if (trackId is null)
        {
            if (viewing.IsRecovering) return;
            viewing.IsRecovering = true;
            SelectedStreamImage = null;
            NotifyStreamPending();
            return;
        }

        var replacement = RemoteStreams.FirstOrDefault(tile => !tile.IsLocal && tile.TrackId == trackId);
        if (replacement is null || ReferenceEquals(previous, replacement)) return;

        // The transport may have already rebound the chosen source by the time the UI
        // processes its intermediate snapshot. Keep recovery visible until the new frame.
        viewing.IsRecovering = true;
        SelectedStream = replacement;
    }
}
