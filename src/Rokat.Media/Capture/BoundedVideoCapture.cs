using System.Runtime.CompilerServices;
using Rokat.Media.Frames;

namespace Rokat.Media.Capture;

/// <summary>Bounds video queues, disposes stale frames, and cancels native producers on shutdown.</summary>
public abstract class BoundedVideoCapture : IVideoCapture
{
    private readonly Lock _sync = new();
    private readonly int _queueCapacity;
    private readonly VideoCaptureDiagnostics _diagnostics;
    private CaptureRun? _active;
    private bool _disposed;
    private Task? _disposeTask;

    protected BoundedVideoCapture(int queueCapacity = 2)
    {
        if (queueCapacity is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity), queueCapacity,
                "Video queues retain at most two frames.");

        _queueCapacity = queueCapacity;
        _diagnostics = new VideoCaptureDiagnostics(queueCapacity);
    }

    public event EventHandler<VideoCaptureFormatChangedEventArgs>? FormatChanged;
    public event EventHandler<VideoCaptureStoppedEventArgs>? Stopped;
    public VideoCaptureDiagnosticsSnapshot Diagnostics => _diagnostics.Snapshot;

    public Task<IReadOnlyList<CaptureSource>> GetSourcesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        return GetSourcesCoreAsync(cancellationToken);
    }

    public async IAsyncEnumerable<VideoFrame> CaptureAsync(
        string sourceId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        cancellationToken.ThrowIfCancellationRequested();
        CaptureRun run;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active is not null) throw new InvalidOperationException("Only one video capture can run at a time.");
            run = new CaptureRun(new VideoFrameQueue(_queueCapacity, _diagnostics), cancellationToken);
            _active = run;
            // Capture callbacks and producer work must never run on the caller's UI thread.
            run.Producer = Task.Run(() => ProduceAsync(sourceId, run), CancellationToken.None);
        }

        try
        {
            await foreach (var frame in run.Queue.ReadAllAsync(run.Cancellation.Token).ConfigureAwait(false))
                yield return frame;

            await run.Producer.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await StopRunAsync(run).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_active, run)) _active = null;
                }

                run.Cancellation.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_sync)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _disposeTask = DisposeAsync(_active);
            }

            disposeTask = _disposeTask;
        }

        await disposeTask.ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    protected abstract Task<IReadOnlyList<CaptureSource>> GetSourcesCoreAsync(CancellationToken cancellationToken);

    protected virtual IAsyncEnumerable<VideoFrame> CaptureCoreAsync(string sourceId,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Adapters with native callbacks can publish directly into the bounded capture queue.</summary>
    protected virtual async Task ProduceFramesAsync(string sourceId, Action<VideoFrame> publish,
        CancellationToken cancellationToken)
    {
        await foreach (var frame in CaptureCoreAsync(sourceId, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
            publish(frame);
    }

    protected virtual ValueTask DisposeCoreAsync()
    {
        return ValueTask.CompletedTask;
    }

    private async Task DisposeAsync(CaptureRun? active)
    {
        try
        {
            if (active is not null) await StopRunAsync(active).ConfigureAwait(false);
        }
        finally
        {
            await DisposeCoreAsync().ConfigureAwait(false);
        }
    }

    private static async Task StopRunAsync(CaptureRun run)
    {
        // The consumer may be holding its last yielded frame. Shutdown owns only
        // queued frames and must not wait for that consumer to request another.
        try
        {
            await run.Cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The producer may have completed and released the same cancellation source first.
        }

        run.Queue.Dispose();
        await run.Producer.ConfigureAwait(false);
    }

    private async Task ProduceAsync(string sourceId, CaptureRun run)
    {
        VideoCaptureFrameFormat? previous = null;
        var reason = VideoCaptureStopReason.Completed;
        Exception? error = null;
        try
        {
            await ProduceFramesAsync(sourceId, Publish, run.Cancellation.Token).ConfigureAwait(false);

            void Publish(VideoFrame frame)
            {
                try
                {
                    ValidateFrame(frame);
                    var current = new VideoCaptureFrameFormat(frame.Width, frame.Height, frame.Format);
                    if (previous is not null && previous != current)
                    {
                        _diagnostics.FormatChanged();
                        FormatChanged?.Invoke(this, new VideoCaptureFormatChangedEventArgs(previous, current));
                    }

                    previous = current;
                }
                catch
                {
                    frame.Dispose();
                    _diagnostics.Rejected();
                    throw;
                }

                run.Queue.Write(frame);
            }
        }
        catch (VideoCaptureSourceClosedException)
        {
            reason = VideoCaptureStopReason.SourceClosed;
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            lock (_sync)
            {
                reason = _disposed ? VideoCaptureStopReason.Disposed : VideoCaptureStopReason.Canceled;
            }
        }
        catch (Exception exception)
        {
            error = exception;
            reason = VideoCaptureStopReason.Error;
        }
        finally
        {
            if (error is null && run.Cancellation.IsCancellationRequested)
                lock (_sync)
                {
                    reason = _disposed ? VideoCaptureStopReason.Disposed : VideoCaptureStopReason.Canceled;
                }

            run.Queue.Complete(error);
            _diagnostics.Stopped(error);
            Stopped?.Invoke(this, new VideoCaptureStoppedEventArgs(reason, error));
        }
    }

    private static void ValidateFrame(VideoFrame frame)
    {
        if (frame.Width is < 1 or > 7680 || frame.Height is < 1 or > 4320)
            throw new InvalidDataException("Video capture returned an invalid packed pixel frame.");
        try
        {
            PackedVideoFrameGeometry.Validate(frame.Width, frame.Height, frame.Stride, frame.Format,
                frame.Pixels.Length);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("Video capture returned an invalid packed pixel frame.");
        }
    }

    /// <summary>Owns the cancellation and queue for one native capture producer.</summary>
    private sealed class CaptureRun(VideoFrameQueue queue, CancellationToken cancellationToken)
    {
        public CancellationTokenSource Cancellation { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        public VideoFrameQueue Queue { get; } = queue;
        public Task Producer { get; set; } = Task.CompletedTask;
    }
}
