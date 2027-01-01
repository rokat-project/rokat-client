using System.Diagnostics;
using System.Threading.Channels;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Transport;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Tracks;

/// <summary>Samples one captured frame on demand, independently of video encoding and its pacing queue.</summary>
internal sealed class PionScreenPreviewSender(Guid publicationId)
{
    private readonly Channel<long> _requests = Channel.CreateBounded<long>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private TaskCompletionSource<VideoFrame>? _nextFrame;
    private long _lastRequest;

    public bool IsRequested => Volatile.Read(ref _nextFrame) is not null;

    // The sole bridge reader dispatches demands. A late demand cannot activate a replacement publication.
    public void Request(Guid id, long epoch)
    {
        if (id != publicationId || epoch <= 0 || IsRequested) return;
        var now = Stopwatch.GetTimestamp();
        if (_lastRequest != 0 && Stopwatch.GetElapsedTime(_lastRequest, now) < TimeSpan.FromSeconds(2)) return;
        if (_requests.Writer.TryWrite(epoch)) _lastRequest = now;
    }

    public void Sample(VideoFrame frame)
    {
        var next = Volatile.Read(ref _nextFrame);
        if (next is null || next.Task.IsCompleted) return;
        var lease = frame.Retain();
        if (!next.TrySetResult(lease)) lease.Dispose();
    }

    public async Task RunAsync(Action demandChanged,
        Func<PionScreenPreviewFrame, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            await foreach (var epoch in _requests.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var image = await CaptureAsync(demandChanged, timeout.Token).ConfigureAwait(false);
                    if (image is not null && !timeout.IsCancellationRequested)
                        await send(new PionScreenPreviewFrame(publicationId, epoch, image), timeout.Token)
                            .ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Optional snapshots must never interrupt the publication. Retry only on fresh demand.
                    if (ct.IsCancellationRequested) return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<byte[]?> CaptureAsync(Action demandChanged, CancellationToken ct)
    {
        var next = new TaskCompletionSource<VideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => next.TrySetCanceled(ct));
        Volatile.Write(ref _nextFrame, next);
        try
        {
            demandChanged();
            using var frame = await next.Task.ConfigureAwait(false);
            Volatile.Write(ref _nextFrame, null);
            demandChanged();
            ct.ThrowIfCancellationRequested();
            using var thumbnail = VideoThumbnail.Copy(frame);
            return ScreenPreviewCodec.Encode(thumbnail);
        }
        finally
        {
            if (Interlocked.Exchange(ref _nextFrame, null) is not null)
            {
                // Also release a sample racing a failed demand callback.
                if (!next.TrySetCanceled() && next.Task.IsCompletedSuccessfully)
                    (await next.Task.ConfigureAwait(false)).Dispose();
                demandChanged();
            }
        }
    }
}
