using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Rokat.Media.Frames;
using Rokat.Media.Video;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Coalesces borrowed frames on a media worker and swaps two reusable bitmap surfaces without blocking publication on the UI.</summary>
public sealed class VideoFramePresenter : IVideoFramePresenter
{
    private readonly Action<Bitmap?> _setImage;
    private readonly Action<VideoPresentationDelay>? _reportDelay;
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private readonly Channel<bool> _updates = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    });

    private readonly Task _worker;
    private PendingFrame? _pending;
    private WriteableBitmap? _front;
    private WriteableBitmap? _back;
    private Bitmap? _displayed;
    private long _generation;
    private bool _disposed;
    private Exception? _failure;
    private Task? _disposeTask;
    private CancellationTokenSource _swapCancellation = new();
    private readonly HashSet<SurfaceLease> _retired = [];
    private bool _uiStopped;
    private TaskCompletionSource? _surfaceRetirement;
    private long _lastReceivedAt;
    private long _lastDisplayedAt;
    private long _lastDelayReportAt;
    private int _lastDisplayedGen2;

    public VideoFramePresenter(Action<Bitmap?> setImage, Action<VideoPresentationDelay>? reportDelay = null)
    {
        _setImage = setImage ?? throw new ArgumentNullException(nameof(setImage));
        _reportDelay = reportDelay;
        Dispatcher.UIThread.ShutdownStarted += OnDispatcherShutdown;
        _worker = Task.Run(PumpAsync);
    }

    public Task PresentAsync(VideoFrame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Width is < 1 or > 7680 || frame.Height is < 1 or > 4320
                                         || frame.Format is not (VideoPixelFormat.Bgra32 or VideoPixelFormat.Rgba32)
                                         || frame.Stride < checked(frame.Width * 4) ||
                                         frame.Pixels.Length < checked(frame.Stride * frame.Height))
            throw new InvalidDataException("Preview pixels do not match the video dimensions.");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_uiStopped) return Task.CompletedTask;
            if (_failure is not null) throw new InvalidOperationException("Video preview failed.", _failure);
            _pending?.Frame.Dispose();
            _pending = null;
            var receivedAt = Stopwatch.GetTimestamp();
            var inputGap = _lastReceivedAt == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_lastReceivedAt, receivedAt);
            _lastReceivedAt = receivedAt;
            // Retain the immutable pixels until the worker copies them into the reusable bitmap.
            // A superseded pending lease is released above without allocating another frame-sized buffer.
            _pending = new PendingFrame(frame.Retain(), _generation, receivedAt, inputGap, cancellationToken);
            _updates.Writer.TryWrite(true);
        }

        return Task.CompletedTask;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_disposed) return;
            _generation++;
            _swapCancellation.Cancel();
            _swapCancellation.Dispose();
            _swapCancellation = new CancellationTokenSource();
            _pending?.Frame.Dispose();
            _pending = null;
            _failure = null;
            _lastReceivedAt = 0;
            _lastDisplayedAt = 0;
        }

        // Once clearing starts, cancellation must not leave a stale private preview visible.
        await _renderGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RetireSurfaces();
        }
        finally
        {
            _renderGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var _ in _updates.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                PendingFrame? pending;
                lock (_sync)
                {
                    pending = _pending;
                    _pending = null;
                }

                if (pending is null) continue;
                using (pending.Frame)
                {
                    var ownsGate = false;
                    var swapToken = CancellationToken.None;
                    try
                    {
                        await _renderGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                        ownsGate = true;
                        Task? retirement;
                        lock (_sync)
                        {
                            if (_disposed || pending.Generation != _generation ||
                                pending.Cancellation.IsCancellationRequested) continue;
                            swapToken = _swapCancellation.Token;
                            retirement = _surfaceRetirement?.Task;
                        }

                        // New bitmap allocation waits for detached owners to leave the UI, while incoming frames still coalesce.
                        if (retirement is not null)
                            await retirement.WaitAsync(swapToken).WaitAsync(_lifetime.Token).ConfigureAwait(false);
                        var copyingAt = Stopwatch.GetTimestamp();
                        CopyToBack(pending.Frame);
                        var copiedAt = Stopwatch.GetTimestamp();
                        VideoPresentationDelay? delay = null;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            lock (_sync)
                            {
                                if (_disposed || pending.Generation != _generation ||
                                    pending.Cancellation.IsCancellationRequested) return;
                                var displayingAt = Stopwatch.GetTimestamp();
                                var gen2 = GC.CollectionCount(2);
                                (_front, _back) = (_back, _front);
                                _setImage(_front);
                                _displayed = _front;
                                delay = new VideoPresentationDelay(pending.InputGap,
                                    Stopwatch.GetElapsedTime(pending.ReceivedAt, copyingAt),
                                    Stopwatch.GetElapsedTime(copyingAt, copiedAt),
                                    Stopwatch.GetElapsedTime(copiedAt, displayingAt),
                                    Stopwatch.GetElapsedTime(displayingAt),
                                    _lastDisplayedAt == 0
                                        ? TimeSpan.Zero
                                        : Stopwatch.GetElapsedTime(_lastDisplayedAt, displayingAt),
                                    _lastDisplayedAt == 0 ? 0 : gen2 - _lastDisplayedGen2, pending.Frame.Width,
                                    pending.Frame.Height);
                                _lastDisplayedAt = displayingAt;
                                _lastDisplayedGen2 = gen2;
                            }
                        }).GetTask().WaitAsync(swapToken).WaitAsync(_lifetime.Token).ConfigureAwait(false);
                        if (delay is { } measured) ReportDelay(measured);
                    }
                    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException) when (swapToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception error)
                    {
                        lock (_sync)
                        {
                            if (!_disposed && pending.Generation == _generation)
                                _failure = error;
                        }
                    }
                    finally
                    {
                        if (ownsGate) _renderGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private void ReportDelay(VideoPresentationDelay delay)
    {
        if (_reportDelay is null) return;
        var threshold = TimeSpan.FromMilliseconds(150);
        if (delay.InputGap < threshold && delay.Queue < threshold && delay.BitmapCopy < threshold &&
            delay.UiWait < threshold && delay.UiBindings < threshold && delay.DisplayGap < threshold) return;
        var now = Stopwatch.GetTimestamp();
        if (_lastDelayReportAt != 0 &&
            Stopwatch.GetElapsedTime(_lastDelayReportAt, now) < TimeSpan.FromSeconds(5)) return;
        _lastDelayReportAt = now;
        try
        {
            _reportDelay(delay);
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Video delay diagnostics failed: {error.GetType().Name}");
        }
    }

    private void CopyToBack(VideoFrame frame)
    {
        var format = frame.Format == VideoPixelFormat.Bgra32 ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888;
        var size = new PixelSize(frame.Width, frame.Height);
        if (_back is null || _back.PixelSize != size || _back.Format != format)
        {
            _back?.Dispose();
            _back = new WriteableBitmap(size, new Vector(96, 96), format, AlphaFormat.Opaque);
        }

        // Avalonia's bitmap lock serializes writes against rendering, including reuse of the previous front surface.
        byte[]? rented = null;
        if (!MemoryMarshal.TryGetArray(frame.Pixels, out var pixels))
        {
            rented = ArrayPool<byte>.Shared.Rent(frame.Pixels.Length);
            frame.Pixels.Span.CopyTo(rented);
            pixels = new ArraySegment<byte>(rented, 0, frame.Pixels.Length);
        }

        try
        {
            using var buffer = _back.Lock();
            var rowBytes = checked(frame.Width * 4);
            if (frame.Stride == rowBytes && buffer.RowBytes == rowBytes)
                Marshal.Copy(pixels.Array!, pixels.Offset, buffer.Address, checked(rowBytes * frame.Height));
            else
                for (var row = 0; row < frame.Height; row++)
                    Marshal.Copy(pixels.Array!, pixels.Offset + row * frame.Stride,
                        buffer.Address + row * buffer.RowBytes, rowBytes);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void RetireSurfaces()
    {
        var lease = new SurfaceLease(_front, _back);
        _front = null;
        _back = null;
        long generation;
        lock (_sync)
        {
            generation = _generation;
            if (_uiStopped)
            {
                lease.Dispose();
                return;
            }

            _retired.Add(lease);
            if (lease.HasSurfaces)
                _surfaceRetirement ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (Dispatcher.UIThread.CheckAccess()) Clear();
        else Dispatcher.UIThread.Post(Clear, DispatcherPriority.Send);
        return;

        void Clear()
        {
            try
            {
                lock (_sync)
                {
                    // A later Clear can change the generation before this callback runs, while the old surface is still visible.
                    if (!(lease.Contains(_displayed) || (_displayed is null && generation == _generation))) return;

                    _setImage(null);
                    _displayed = null;
                }
            }
            finally
            {
                lease.Dispose();
                lock (_sync)
                {
                    _retired.Remove(lease);
                    if (!_retired.Any(value => value.HasSurfaces))
                    {
                        _surfaceRetirement?.TrySetResult();
                        _surfaceRetirement = null;
                    }

                    if (_disposed && _retired.Count == 0) Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdown;
                }
            }
        }
    }

    private async Task DisposeCoreAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            _generation++;
            _swapCancellation.Cancel();
            _pending?.Frame.Dispose();
            _pending = null;
            _updates.Writer.TryComplete();
            _lifetime.Cancel();
        }

        await _worker.ConfigureAwait(false);
        await _renderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            RetireSurfaces();
            // A live Image.Source must be cleared before releasing its Bitmap owner.
            // Dispatcher shutdown clears it synchronously; no cleanup waits for dispatcher progress.
        }
        finally
        {
            lock (_sync)
            {
                if (_uiStopped || _retired.Count == 0)
                    Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdown;
            }

            _renderGate.Release();
            _swapCancellation.Dispose();
            _lifetime.Dispose();
        }
    }

    private void OnDispatcherShutdown(object? sender, EventArgs args)
    {
        SurfaceLease[] retired;
        lock (_sync)
        {
            _uiStopped = true;
            _generation++;
            try
            {
                _swapCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Dispatcher shutdown can race the final presenter cleanup.
            }

            retired = [.. _retired];
            _retired.Clear();
            _surfaceRetirement?.TrySetResult();
            _surfaceRetirement = null;
            _pending?.Frame.Dispose();
            _pending = null;
            try
            {
                _setImage(null);
            }
            catch (Exception error)
            {
                _failure = error;
            }

            _displayed = null;
            Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdown;
        }

        foreach (var lease in retired) lease.Dispose();
    }

    /// <summary>Releases detached bitmap owners once, whether cleanup runs on the UI or after dispatcher shutdown.</summary>
    private sealed class SurfaceLease(WriteableBitmap? front, WriteableBitmap? back) : IDisposable
    {
        private int _disposed;
        public bool HasSurfaces => front is not null || back is not null;

        public bool Contains(Bitmap? value)
        {
            return value is not null && (ReferenceEquals(value, front) || ReferenceEquals(value, back));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            front?.Dispose();
            back?.Dispose();
        }
    }

    /// <summary>Owns one coalesced pixel copy until the preview worker presents or discards it.</summary>
    private sealed record PendingFrame(
        VideoFrame Frame,
        long Generation,
        long ReceivedAt,
        TimeSpan InputGap,
        CancellationToken Cancellation);
}

/// <summary>Describes an observed preview delay without storing source titles, images or credentials.</summary>
public readonly record struct VideoPresentationDelay(
    TimeSpan InputGap,
    TimeSpan Queue,
    TimeSpan BitmapCopy,
    TimeSpan UiWait,
    TimeSpan UiBindings,
    TimeSpan DisplayGap,
    int Gen2Collections,
    int Width,
    int Height);
