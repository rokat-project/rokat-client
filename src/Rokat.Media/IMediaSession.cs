using Rokat.Media.Frames;

namespace Rokat.Media;

public enum MediaConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}

public enum MediaDisconnectReason
{
    Unknown,
    ClientInitiated,
    SignalClose
}

/// <summary>Reports a media room connection state transition.</summary>
public sealed class MediaConnectionStateChangedEventArgs(MediaConnectionState state) : EventArgs
{
    public MediaConnectionState State { get; } = state;
}

/// <summary>Reports why the media room disconnected.</summary>
public sealed class MediaDisconnectedEventArgs(MediaDisconnectReason reason) : EventArgs
{
    public MediaDisconnectReason Reason { get; } = reason;
}

public enum MediaTrackSource
{
    Microphone,
    Camera,
    Screen,
    ScreenAudio
}

public enum MediaTrackKind
{
    Audio,
    Video
}

public sealed record MediaRemoteTrack(
    string TrackId,
    string ParticipantIdentity,
    string TrackName,
    MediaTrackKind Kind,
    MediaTrackSource? Source,
    bool? IsMuted = null)
{
    internal bool HasScreenPreview { get; init; }
}

/// <summary>Provides a newly subscribed remote track and its media subscription.</summary>
public sealed class MediaTrackSubscribedEventArgs(
    MediaRemoteTrack track,
    IMediaSubscription subscription) : EventArgs
{
    public MediaRemoteTrack Track { get; } = track;
    public IMediaSubscription Subscription { get; } = subscription;
}

/// <summary>Identifies the subscription that no longer owns a remote track.</summary>
public sealed class MediaTrackUnsubscribedEventArgs(MediaRemoteTrack track, IMediaSubscription subscription) : EventArgs
{
    public MediaRemoteTrack Track { get; } = track;
    public IMediaSubscription Subscription { get; } = subscription;
}

/// <summary>Reads one remote media track on a media worker.</summary>
public interface IMediaSubscription : IAsyncDisposable
{
    MediaRemoteTrack Track { get; }
    IAsyncEnumerable<AudioFrame> ReadAudioAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<VideoFrame> ReadVideoAsync(CancellationToken cancellationToken = default);
}

public sealed record MediaAudioFormat(int SampleRate, int Channels, int? TargetBitrateKbps = null)
{
    public void Validate()
    {
        if (SampleRate is < 8_000 or > 192_000)
            throw new ArgumentOutOfRangeException(nameof(SampleRate),
                "The audio sample rate must be between 8000 and 192000 Hz.");

        if (Channels is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(Channels), "The audio channel count must be between 1 and 8.");

        if (TargetBitrateKbps is < 1 or > 510)
            throw new ArgumentOutOfRangeException(nameof(TargetBitrateKbps),
                "The target audio bitrate must be between 1 and 510 kbit/s.");
    }
}

public enum MediaVideoCodec
{
    Av1 = 0,
    H264 = 1
}

/// <summary>Reports which screen codecs have an operational hardware encoder on this machine.</summary>
public readonly record struct ScreenEncoderCapabilities(bool Av1Hardware, bool H264Hardware)
{
    public bool H264Amf { get; init; }
    public MediaVideoCodec PreferredCodec => Av1Hardware ? MediaVideoCodec.Av1 : MediaVideoCodec.H264;
}

/// <summary>Probes the encoders used by the active media implementation.</summary>
public interface IMediaScreenEncoderCapabilities
{
    Task<ScreenEncoderCapabilities> GetScreenEncoderCapabilitiesAsync();
}

public sealed record MediaVideoFormat(
    int Width,
    int Height,
    int? FramesPerSecond = null,
    int? TargetBitrateKbps = null,
    MediaVideoCodec Codec = MediaVideoCodec.Av1)
{
    /// <summary>Uses CPU scaling and encoding for a local screen publication.</summary>
    public bool UseCpuScreenProcessing { get; init; }

    public void Validate()
    {
        if (Width is < 1 or > 7680)
            throw new ArgumentOutOfRangeException(nameof(Width), "The video width must be between 1 and 7680 pixels.");

        if (Height is < 1 or > 4320)
            throw new ArgumentOutOfRangeException(nameof(Height),
                "The video height must be between 1 and 4320 pixels.");

        if (FramesPerSecond is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(FramesPerSecond),
                "The video frame rate must be between 1 and 60 frames per second.");
        if (TargetBitrateKbps is < 1 or > 25_000)
            throw new ArgumentOutOfRangeException(nameof(TargetBitrateKbps),
                "The target video bitrate must be between 1 and 25000 kbit/s.");
        if (!Enum.IsDefined(Codec)) throw new ArgumentOutOfRangeException(nameof(Codec));
    }
}

public interface IMediaPublication : IAsyncDisposable
{
    MediaTrackSource Source { get; }
    string TrackName { get; }
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>Connects to a media room and publishes owned frames, disposing each submitted or rejected frame.</summary>
public interface IMediaSession : IAsyncDisposable
{
    MediaConnectionState State { get; }
    event EventHandler<MediaConnectionStateChangedEventArgs>? StateChanged;
    event EventHandler? Reconnecting;
    event EventHandler? Reconnected;
    event EventHandler<MediaDisconnectedEventArgs>? Disconnected;
    event EventHandler<MediaTrackSubscribedEventArgs>? TrackSubscribed;
    event EventHandler<MediaTrackUnsubscribedEventArgs>? TrackUnsubscribed;
    /// <summary>Scopes signaling and ICE to the application server that issued the room grant.</summary>
    Task ConnectAsync(Uri mediaServer, string roomToken, Guid instanceId, string identityKey,
        Uri authenticatedOrigin, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    Task<IMediaPublication> PublishAudioAsync(
        MediaTrackSource source,
        string trackName,
        MediaAudioFormat format,
        IAsyncEnumerable<AudioFrame> frames,
        CancellationToken cancellationToken = default);

    Task<IMediaPublication> PublishVideoAsync(
        MediaTrackSource source,
        string trackName,
        MediaVideoFormat format,
        IAsyncEnumerable<VideoFrame> frames,
        CancellationToken cancellationToken = default);
}

/// <summary>Allows a queued microphone frame only while its captured input binding remains current.</summary>
public readonly record struct MediaAudioTransmitPermit(long Revision, long BindingRevision, bool IsAllowed);
