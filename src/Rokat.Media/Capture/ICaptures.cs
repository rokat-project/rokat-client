using Rokat.Media.Frames;

namespace Rokat.Media.Capture;

public sealed record CaptureSource(string Id, string DisplayName)
{
    public bool IsDefault { get; init; }
}

public enum CaptureSupport
{
    Supported,
    Unsupported,
    RequiresHostIntegration
}

/// <summary>Reports whether a capture adapter can start and provides the reason when unavailable.</summary>
public sealed record CaptureCapability(CaptureSupport Support, string Description);

/// <summary>Describes whether a platform adapter can produce frames on this host.</summary>
public interface ICaptureCapabilityProvider
{
    CaptureCapability Capability { get; }
}

public enum VideoCaptureStopReason
{
    Completed,
    Canceled,
    SourceClosed,
    DeviceUnavailable,
    Error,
    Disposed
}

/// <summary>Ends capture normally when a user-selected native window or device closes.</summary>
public sealed class VideoCaptureSourceClosedException() : Exception("The selected capture source closed.");

public sealed record VideoCaptureFrameFormat(int Width, int Height, VideoPixelFormat PixelFormat);

/// <summary>Reports the format transition observed while a video capture source is running.</summary>
public sealed class VideoCaptureFormatChangedEventArgs(
    VideoCaptureFrameFormat? previous,
    VideoCaptureFrameFormat current) : EventArgs
{
    public VideoCaptureFrameFormat? Previous { get; } = previous;
    public VideoCaptureFrameFormat Current { get; } = current;
}

/// <summary>Reports why a video capture stream stopped and includes the failure when one occurred.</summary>
public sealed class VideoCaptureStoppedEventArgs(VideoCaptureStopReason reason, Exception? error = null) : EventArgs
{
    public VideoCaptureStopReason Reason { get; } = reason;
    public Exception? Error { get; } = error;
}

public sealed record VideoCaptureDiagnosticsSnapshot(
    long FramesProduced,
    long FramesDelivered,
    long FramesDropped,
    long FramesRejected,
    long BytesProduced,
    long FormatChanges,
    long SourceStops,
    long Errors,
    int QueueDepth,
    int QueueCapacity,
    TimeSpan? LastFrameTimestamp,
    int MaximumQueueDepth = 0);

/// <summary>Reports the bounded lifecycle and counters of a video capture adapter.</summary>
public interface IVideoCapture : IAsyncDisposable
{
    Task<IReadOnlyList<CaptureSource>> GetSourcesAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<VideoFrame> CaptureAsync(string sourceId, CancellationToken cancellationToken = default);
    event EventHandler<VideoCaptureFormatChangedEventArgs>? FormatChanged;
    event EventHandler<VideoCaptureStoppedEventArgs>? Stopped;
    VideoCaptureDiagnosticsSnapshot Diagnostics { get; }
}

/// <summary>Frames are produced on media workers, with bounded queues owned by the implementation.</summary>
public interface IMicrophoneCapture : IAsyncDisposable
{
    /// <summary>Advances the callback privacy epoch, discards older queued PCM, and silences capture while closed.</summary>
    void SetPrivacyEpoch(long epoch, bool closed);

    IAsyncEnumerable<AudioFrame> CaptureAsync(string deviceId, CancellationToken cancellationToken = default);
}

public interface ICameraCapture : IVideoCapture;

public interface IScreenCapture : IVideoCapture;

/// <summary>Validates one source on the preview worker for a capture adapter that already uses a preview profile.</summary>
public interface ILocalVideoPreviewCapture
{
    void ValidatePreviewSource(string sourceId, CancellationToken cancellationToken);
}

/// <summary>Pauses frame preparation while retaining source lifetime and close notifications.</summary>
public interface IVideoFramePreparationControl
{
    void SetFramePreparationEnabled(bool enabled);
}

/// <summary>Controls frame preparation and capture size for screen sources.</summary>
public interface IVideoCaptureDemandControl : IVideoFramePreparationControl
{
    /// <summary>Applies publication limits before a native frame is copied to CPU memory.</summary>
    void SetCaptureTarget(ScreenCaptureTarget? target);
}

/// <summary>Applies capture ceilings before publication; returned startup dimensions must not constrain later window resizing.</summary>
public interface IScreenCaptureProfileControl
{
    Task<MediaVideoFormat> ConfigureAsync(string sourceId, MediaVideoFormat profile,
        CancellationToken cancellationToken = default);
}

public sealed record ScreenCaptureSourceInfo(int Width, int Height, bool IsWindow);

/// <summary>Reads native source dimensions without opening capture or publishing a media track.</summary>
public interface IScreenCaptureSourceInfo
{
    Task<ScreenCaptureSourceInfo> GetSourceInfoAsync(string sourceId, CancellationToken cancellationToken = default);
}

/// <summary>Explains why a chosen screen profile exceeds the selected source's native resolution.</summary>
public sealed class ScreenCaptureProfileUnavailableException(
    MediaVideoFormat requested,
    int sourceWidth,
    int sourceHeight)
    : InvalidOperationException(
        $"The selected source is {sourceWidth} × {sourceHeight}; it cannot supply {requested.Width} × {requested.Height} without upscaling.")
{
    public MediaVideoFormat Requested { get; } = requested;
    public int SourceWidth { get; } = sourceWidth;
    public int SourceHeight { get; } = sourceHeight;
}

public interface ISystemAudioCapture : IAsyncDisposable
{
    IAsyncEnumerable<AudioFrame> CaptureAsync(string sourceId, CancellationToken cancellationToken = default);
}
