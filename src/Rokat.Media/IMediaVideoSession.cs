namespace Rokat.Media;

/// <summary>Identifies a chosen video source, optionally pinned to one publication.</summary>
public sealed record MediaVideoTarget(string ParticipantIdentity, MediaTrackSource Source, string? TrackId = null)
{
    public string? FindTrackId(IReadOnlyList<MediaRemoteTrack> tracks)
    {
        // The presenter resolves a camera on each frame without allocating a filtered catalog.
        for (int i = 0, count = tracks.Count; i < count; i++)
        {
            var track = tracks[i];
            if (track.Kind == MediaTrackKind.Video && track.ParticipantIdentity == ParticipantIdentity &&
                track.Source == Source && (TrackId is null || TrackId == track.TrackId))
                return track.TrackId;
        }

        return null;
    }
}

public readonly record struct MediaVideoDisplaySize(int Width, int Height);

/// <summary>Provides the complete video reception contract, including an engine-owned viewing choice and silent thumbnails.</summary>
public interface IMediaVideoSession : IMediaSession, IMediaSubscriptionSnapshot
{
    /// <summary>Returns the retained participant/source choice, or null when the engine has cleared it.</summary>
    MediaVideoTarget? SelectedVideoTarget { get; }

    /// <summary>Confirms that the current transport still owns a running source after reconnect.</summary>
    bool IsPublicationActive(IMediaPublication publication) => false;

    Task<IReadOnlyList<MediaRemoteTrack>> GetRemoteTracksAsync(CancellationToken cancellationToken = default);

    /// <summary>Suppresses camera/screen video while retaining microphone and selected screen audio.</summary>
    Task SetVideoReceptionEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task SelectVideoAsync(MediaVideoTarget? target, CancellationToken cancellationToken = default);
    Task SetThumbnailTrackAsync(string? trackId, CancellationToken cancellationToken = default);
    Task SetVideoDisplaySizeAsync(MediaVideoDisplaySize? size, CancellationToken cancellationToken = default);
}
