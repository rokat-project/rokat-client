namespace Rokat.Media;

/// <summary>Provides ordered remote publication snapshots without waiting for frame or thumbnail work.</summary>
public interface IMediaRemoteTrackEvents
{
    event EventHandler<MediaRemoteTracksChangedEventArgs>? RemoteTracksChanged;
}

/// <summary>Identifies one current-generation snapshot of remote publications in a media room.</summary>
public sealed class MediaRemoteTracksChangedEventArgs(
    long revision,
    IReadOnlyList<MediaRemoteTrack> tracks) : EventArgs
{
    public long Revision { get; } = revision;
    public IReadOnlyList<MediaRemoteTrack> Tracks { get; } = tracks;
}
