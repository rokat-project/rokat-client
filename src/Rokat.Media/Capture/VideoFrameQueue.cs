using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Frames;

namespace Rokat.Media.Capture;

/// <summary>Retains recent frames and disposes every frame displaced before delivery.</summary>
internal sealed class VideoFrameQueue : IDisposable
{
    private readonly Lock _sync = new();
    private readonly VideoCaptureDiagnostics _diagnostics;
    private readonly Channel<VideoFrame> _channel;
    private bool _completed;

    public VideoFrameQueue(int capacity, VideoCaptureDiagnostics diagnostics)
    {
        _diagnostics = diagnostics;
        _channel = Channel.CreateBounded<VideoFrame>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false, // Shutdown can drain while the consumer is waiting.
            SingleWriter = true,
            AllowSynchronousContinuations = false
        }, DropQueuedFrame);
    }

    public void Write(VideoFrame frame)
    {
        lock (_sync)
        {
            _diagnostics.Produced(frame);
            if (_completed || !_channel.Writer.TryWrite(frame))
            {
                frame.Dispose();
                _diagnostics.Dropped(false);
                return;
            }

            _diagnostics.Queued();
        }
    }

    public async IAsyncEnumerable<VideoFrame> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            while (true)
            {
                VideoFrame? frame;
                lock (_sync)
                {
                    if (!_channel.Reader.TryRead(out frame)) break;
                    _diagnostics.Delivered();
                }

                yield return frame;
            }
    }

    public void Complete(Exception? error = null)
    {
        lock (_sync)
        {
            if (_completed) return;
            _completed = true;
            _channel.Writer.TryComplete(error);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            Complete();
            while (_channel.Reader.TryRead(out var frame))
                DropQueuedFrame(frame);
        }
    }

    private void DropQueuedFrame(VideoFrame frame)
    {
        frame.Dispose();
        _diagnostics.Dropped(true);
    }
}
