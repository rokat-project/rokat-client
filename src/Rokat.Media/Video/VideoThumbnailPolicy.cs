namespace Rokat.Media.Video;

/// <summary>Controls sampling cadence and fairly selects the oldest eligible thumbnail.</summary>
internal static class VideoThumbnailPolicy
{
    internal static bool IsSelectedPublisher(MediaRemoteTrack track, MediaVideoTarget? selected) =>
        selected is not null && selected.ParticipantIdentity == track.ParticipantIdentity &&
        selected.Source == track.Source;

    internal static TimeSpan RefreshInterval(bool voiceRoomVisible) =>
        TimeSpan.FromSeconds(voiceRoomVisible ? 3 : 15);

    internal static bool IsRequested(MediaRemoteTrack track, bool voiceRoomVisible, bool catalogVisible,
        IReadOnlySet<string>? visibleTracks) =>
        voiceRoomVisible && track.Source == MediaTrackSource.Screen ||
        catalogVisible && (visibleTracks is null || visibleTracks.Contains(track.TrackId));

    internal static MediaRemoteTrack? Select(IEnumerable<MediaRemoteTrack> candidates,
        IReadOnlyDictionary<string, DateTimeOffset> sampled, DateTimeOffset now, bool voiceRoomVisible,
        bool catalogVisible, IReadOnlySet<string>? visibleTracks)
    {
        // Both surfaces share one slot. Apply each track's cadence before comparing their ages.
        MediaRemoteTrack? oldest = null;
        var oldestTime = DateTimeOffset.MaxValue;
        foreach (var track in candidates)
        {
            if (!IsRequested(track, voiceRoomVisible, catalogVisible, visibleTracks)) continue;
            if (!sampled.TryGetValue(track.TrackId, out var time)) return track;
            var roomScreen = voiceRoomVisible && track.Source == MediaTrackSource.Screen;
            if (time >= oldestTime || now - time < RefreshInterval(roomScreen)) continue;
            oldest = track;
            oldestTime = time;
        }

        return oldest;
    }
}
