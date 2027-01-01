using System.Threading.Channels;
using Rokat.Media.Capture;
using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Reports queued and dropped frames for a video capture and its publication.</summary>
internal sealed class VideoPublicationQueueDiagnostics(IVideoCapture capture, int? framesPerSecond, int capacity)
{
    private long _dropped;
    public ChannelReader<VideoFrame>? Reader { get; set; }

    public void Dropped(VideoFrame frame)
    {
        Interlocked.Increment(ref _dropped);
        frame.Dispose();
    }

    public IReadOnlyList<MediaQueueDiagnostics> Snapshot(string trackId)
    {
        var frameMilliseconds = framesPerSecond is > 0 ? 1000d / framesPerSecond.Value : (double?)null;
        var depth = Reader is { CanCount: true } reader ? reader.Count : (int?)null;
        var dropped = Interlocked.Read(ref _dropped);
        var captured = capture.Diagnostics;
        return
        [
            new MediaQueueDiagnostics("video.publication", trackId, depth * frameMilliseconds, capacity * frameMilliseconds,
                depth, capacity, dropped, dropped),
            new MediaQueueDiagnostics("video.capture", trackId, captured.QueueDepth * frameMilliseconds,
                captured.QueueCapacity * frameMilliseconds,
                captured.QueueDepth, captured.QueueCapacity, DroppedFrames: captured.FramesDropped,
                ProducedFrames: captured.FramesProduced, RejectedFrames: captured.FramesRejected)
        ];
    }
}
