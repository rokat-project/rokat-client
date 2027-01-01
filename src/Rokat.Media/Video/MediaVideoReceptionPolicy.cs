namespace Rokat.Media.Video;

/// <summary>Keeps microphones independent, permits one selected video and a silent temporary snapshot, and pairs audio only with a selected screen.</summary>
public static class MediaVideoReceptionPolicy
{
    public static bool Allows(MediaRemoteTrack track, MediaVideoTarget? selected, string? thumbnailTrackId,
        bool videoEnabled, string? screenTrackId)
    {
        if (track.Source is null || track.Kind != (track.Source is MediaTrackSource.Camera or MediaTrackSource.Screen
                ? MediaTrackKind.Video
                : MediaTrackKind.Audio)) return false;
        var selectedParticipant = selected?.ParticipantIdentity;
        var selectedSource = selected?.Source;
        var matches = selectedParticipant is not null && track.ParticipantIdentity == selectedParticipant;
        var selectedVideo = matches && track.Source == selectedSource &&
                            (selected!.TrackId is null || selected.TrackId == track.TrackId);
        // The voice room can request one exact screen snapshot even while selected video is paused.
        var thumbnail = track.TrackId == thumbnailTrackId &&
            (videoEnabled ? !matches || track.Source != selectedSource : track.Source == MediaTrackSource.Screen);
        return track.Source switch
        {
            MediaTrackSource.Camera or MediaTrackSource.Screen => (videoEnabled && selectedVideo) || thumbnail,
            MediaTrackSource.ScreenAudio => selected is { Source: MediaTrackSource.Screen } && matches &&
                                            screenTrackId is not null &&
                                            (selected.TrackId is null || selected.TrackId == screenTrackId),
            MediaTrackSource.Microphone => true,
            _ => false
        };
    }
}
