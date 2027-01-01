namespace Rokat.Media.Video;

/// <summary>Decides publication continuity and reconnect recovery without controlling subscriptions or presenters.</summary>
internal static class VideoSelectionPolicy
{
    public static MediaVideoTarget AfterTransportInterruption(MediaVideoTarget target)
    {
        return target with { TrackId = null };
    }

    public static MediaVideoTarget? FindResumedScreen(MediaVideoTarget target, bool recovering,
        IReadOnlyList<MediaRemoteTrack> tracks)
    {
        if (!recovering || target is not { TrackId: null, Source: MediaTrackSource.Screen }) return null;
        var resumed = tracks.FirstOrDefault(track => track.ParticipantIdentity == target.ParticipantIdentity &&
                                                     track.Source == target.Source);
        return resumed is null ? null : target with { TrackId = resumed.TrackId };
    }

    public static bool ShouldClearSelection(MediaVideoTarget selected,
        IReadOnlyList<MediaRemoteTrack> tracks, MediaVideoTarget? engineSelection)
    {
        // A normally ended publication does not authorize automatically watching its successor.
        if (selected.TrackId is { } selectedId && tracks.All(track => track.TrackId != selectedId))
            return true;
        return engineSelection is null;
    }
}
