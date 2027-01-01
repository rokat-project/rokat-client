using System.Diagnostics;
using Rokat.Desktop.Services.Cache;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Decodes GIF and WebP frames on a worker and publishes one immutable frame within the shared image budget.</summary>
internal sealed class GifPlayback : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDisposable _budget;
    private SKImage? _frame;
    private bool _disposed;
    private bool _finished;
    private long _version;
    private volatile bool _running = true;

    private GifPlayback(IDisposable budget)
    {
        _budget = budget;
    }

    public long Version => Interlocked.Read(ref _version);
    public bool IsRunning => _running;

    public static async Task<GifPlayback?> StartAsync(AnimatedImageSource source, CancellationToken cancellationToken)
    {
        using var admission = source.IsServerEmoji
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        admission?.CancelAfter(ServerEmojiLimits.GifQueueTimeout);
        IDisposable? budget;
        try
        {
            budget = await ClientCache.Shared.ReserveAnimationAsync(source.PlaybackBytes,
                admission?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                  admission?.IsCancellationRequested == true)
        {
            return null;
        }
        if (budget is null) return null;
        var playback = new GifPlayback(budget);
        _ = Task.Run(() => playback.RunAsync(source, cancellationToken), CancellationToken.None);
        try
        {
            if (source.IsServerEmoji)
                await playback._ready.Task.WaitAsync(ServerEmojiLimits.GifProcessingTimeout, cancellationToken)
                    .ConfigureAwait(false);
            else
                await playback._ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return playback;
        }
        catch (TimeoutException) when (source.IsServerEmoji && !cancellationToken.IsCancellationRequested)
        {
            // Keep the still frame. Dispose cancels the worker, which retains its memory reservation
            // until the native decoder has returned.
            playback.Dispose();
            return null;
        }
        catch
        {
            playback.Dispose();
            throw;
        }
    }

    private async Task RunAsync(AnimatedImageSource source, CancellationToken cancellationToken)
    {
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            var token = lifetime.Token;
            token.ThrowIfCancellationRequested();
            await using var stream = source.OpenStream();
            using var codec = SKCodec.Create(stream) ??
                              throw new InvalidDataException("The animation cannot be decoded.");
            if (source.IsServerEmoji && (codec.EncodedFormat != SKEncodedImageFormat.Gif ||
                codec.Info.Width != source.Width || codec.Info.Height != source.Height ||
                codec.FrameCount != source.FrameCount))
                throw new InvalidDataException("The server emoji metadata has changed.");
            token.ThrowIfCancellationRequested();
            var frames = codec.FrameInfo;
            if (source.EmojiInspection is { } scan)
                ServerEmojiImageProcessor.VerifyNativeFrames(frames, scan, token);
            if (frames.Length < 2 ||
                (!source.IsProfile && frames.Length > FilePreviewLimits.MaximumAnimationFrames))
                throw new InvalidDataException("The animation frame count is unavailable.");
            var info = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoder = new SequentialAnimationDecoder(codec, info,
                source.IsProfile && !source.IsServerEmoji, frames);
            // Frame disposal and blending use the encoded canvas. Only the frame sent to the compositor is resized.
            using var display = source.DisplaySize.Width == source.Width && source.DisplaySize.Height == source.Height
                ? null
                : new SKBitmap(new SKImageInfo(source.DisplaySize.Width, source.DisplaySize.Height,
                    info.ColorType, info.AlphaType));
            var clock = Stopwatch.StartNew();
            long nextFrameAt = 0;
            long repetition = 0;
            do
            {
                for (var index = 0; index < frames.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var metadata = frames[index];
                    var target = decoder.DecodeFrame(index, token);
                    token.ThrowIfCancellationRequested();
                    var remaining = nextFrameAt - clock.ElapsedMilliseconds;
                    if (remaining > 0)
                        await Task.Delay(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (display is not null && !target.ScalePixels(display,
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
                        throw new InvalidDataException("The animation frame could not be resized.");
                    using var pixels = (display ?? target).PeekPixels();
                    var snapshot = SKImage.FromPixelCopy(pixels) ??
                                   throw new InvalidDataException("The GIF frame cannot be displayed.");
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            snapshot.Dispose();
                            token.ThrowIfCancellationRequested();
                            return;
                        }

                        var previous = _frame;
                        _frame = snapshot;
                        Interlocked.Increment(ref _version);
                        previous?.Dispose();
                    }

                    _ready.TrySetResult();
                    // Zero delays are common in GIFs; bound CPU use and avoid catching up in a burst.
                    var duration = source.IsProfile
                        ? Math.Clamp(metadata.Duration, 20, 60000)
                        : metadata.Duration <= 0
                            ? 100
                            : Math.Max(20, metadata.Duration);
                    nextFrameAt = Math.Max(nextFrameAt, clock.ElapsedMilliseconds) + duration;
                }

                repetition++;
            } while (source.IsProfile || codec.RepetitionCount < 0 || repetition <= codec.RepetitionCount);
        }
        catch (OperationCanceledException)
        {
            _ready.TrySetCanceled(cancellationToken);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _ready.TrySetException(exception);
            Serilog.Log.Debug(exception, "Animation playback stopped after a decode failure");
        }
        finally
        {
            _running = false;
            lock (_gate)
            {
                _finished = true;
                if (_disposed) ReleaseBudget();
            }
        }
    }

    public void Draw(SKCanvas canvas, SKRect source, SKRect destination)
    {
        lock (_gate)
        {
            if (!_disposed && _frame is { } frame)
                canvas.DrawImage(frame, source, destination,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            _frame?.Dispose();
            _frame = null;
            if (_finished) ReleaseBudget();
        }
    }

    private void ReleaseBudget()
    {
        _budget.Dispose();
        _stop.Dispose();
    }
}
