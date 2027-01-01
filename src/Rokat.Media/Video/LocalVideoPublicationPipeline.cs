using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Capture;
using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Previews local capture and keeps a short queue of recent frames for publication.</summary>
internal sealed class LocalVideoPublicationPipeline(
    Func<string, VideoFrame, LocalPreviewPresentation, CancellationToken, Task> present,
    Func<string, bool> prepareFrames) : IMediaQueueDiagnostics
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, VideoPublicationQueueDiagnostics> _queues = new(StringComparer.Ordinal);

    public async IAsyncEnumerable<VideoFrame> CaptureAsync(IVideoCapture capture, string source, string sink,
        [EnumeratorCancellation] CancellationToken cancellationToken, MediaVideoFormat? profile = null,
        Action<VideoFrame>? samplePreview = null)
    {
        using var producerLife = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // One extra screen frame absorbs a bridge acknowledgement extending into the next capture tick.
        var capacity = profile is null ? 1 : 2;
        var diagnostics = new VideoPublicationQueueDiagnostics(capture, profile?.FramesPerSecond, capacity);
        var frames = Channel.CreateBounded<VideoFrame>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        }, diagnostics.Dropped);
        diagnostics.Reader = frames.Reader;
        await using var enumerator =
            capture.CaptureAsync(source, producerLife.Token).GetAsyncEnumerator(producerLife.Token);
        var firstFrame = enumerator.MoveNextAsync();
        lock (_sync)
        {
            _queues[sink] = diagnostics;
        }

        var producer = Task.Run(async () =>
        {
            Exception? failure = null;
            try
            {
                await ProduceAsync(capture, enumerator, firstFrame, sink, profile, frames.Writer, samplePreview,
                    producerLife.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (producerLife.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                frames.Writer.TryComplete(failure);
            }
        }, CancellationToken.None);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                bool ready;
                try
                {
                    ready = await frames.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                if (!ready) yield break;
                if (frames.Reader.TryRead(out var frame)) yield return frame;
            }
        }
        finally
        {
            await producerLife.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
            while (frames.Reader.TryRead(out var stale)) stale.Dispose();
            lock (_sync)
            {
                if (_queues.TryGetValue(sink, out var current) && ReferenceEquals(current, diagnostics))
                    _queues.Remove(sink);
            }
        }
    }

    public IReadOnlyList<MediaQueueDiagnostics> GetQueueDiagnostics()
    {
        KeyValuePair<string, VideoPublicationQueueDiagnostics>[] queues;
        lock (_sync)
        {
            queues = [.. _queues];
        }

        return (MediaQueueDiagnostics[])[.. queues.SelectMany(item => item.Value.Snapshot(item.Key))];
    }

    private async Task ProduceAsync(IVideoCapture capture, IAsyncEnumerator<VideoFrame> enumerator,
        ValueTask<bool> nextFrame, string sink, MediaVideoFormat? profile, ChannelWriter<VideoFrame> frames,
        Action<VideoFrame>? samplePreview, CancellationToken cancellationToken)
    {
        var cadence = new VideoFrameCadence();
        var hasPreparedFrame = false;
        using var presentation = new LocalPreviewPresentation(cancellationToken);
        // Profile-aware capture already paces frames and must not be throttled twice.
        var fps = capture is IScreenCaptureProfileControl ? null : profile?.FramesPerSecond;
        while (true)
        {
            bool hasFrame;
            try
            {
                hasFrame = await nextFrame.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!hasFrame) return;
            var frame = enumerator.Current;
            if (cancellationToken.IsCancellationRequested)
            {
                frame.Dispose();
                return;
            }

            // Preserve one startup preview when publication demand is absent.
            if (!prepareFrames(sink) && hasPreparedFrame)
            {
                frame.Dispose();
                nextFrame = enumerator.MoveNextAsync();
                continue;
            }

            if (fps is { } maximumFps && !cadence.TryTake(frame.Timestamp, maximumFps))
            {
                frame.Dispose();
                nextFrame = enumerator.MoveNextAsync();
                continue;
            }

            try
            {
                if (profile is not null)
                {
                    var scaled = VideoFrameScaler.FitWithin(frame, profile.Width, profile.Height);
                    if (!ReferenceEquals(scaled, frame))
                    {
                        frame.Dispose();
                        frame = scaled;
                    }
                }

                samplePreview?.Invoke(frame);
                await present(sink, frame, presentation, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                frame.Dispose();
                throw;
            }

            hasPreparedFrame = true;
            if (!frames.TryWrite(frame)) frame.Dispose();
            nextFrame = enumerator.MoveNextAsync();
        }
    }
}
