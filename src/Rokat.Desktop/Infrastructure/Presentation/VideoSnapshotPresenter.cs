using System.Buffers;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Rokat.Media.Frames;
using Rokat.Media.Video;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Copies a sampled frame into an immutable, bounded thumbnail and transfers its ownership to the room catalog.</summary>
public sealed class VideoSnapshotPresenter(Func<Bitmap, bool> acceptSnapshot) : IVideoFramePresenter
{
    private const int Width = 320;
    private const int Height = 180;
    private int _disposed;

    public async Task PresentAsync(VideoFrame frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0) return;
        // Media consumers call presenters on their worker. The pixel conversion never runs on the UI thread.
        var snapshot = await Task.Run(() => CreateSnapshot(frame), cancellationToken).ConfigureAwait(false);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested) return;
                if (acceptSnapshot(snapshot)) snapshot = null;
            });
        }
        finally
        {
            snapshot?.Dispose();
        }
    }

    // A completed sample closes its decoder. The immutable catalog image has a separate owner and remains visible.
    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private static Bitmap CreateSnapshot(VideoFrame frame)
    {
        if (frame.Width is < 1 or > 7680 || frame.Height is < 1 or > 4320
                                         || frame.Format is not (VideoPixelFormat.Bgra32 or VideoPixelFormat.Rgba32)
                                         || frame.Stride < checked(frame.Width * 4) ||
                                         frame.Pixels.Length < checked(frame.Stride * frame.Height))
            throw new InvalidDataException("Thumbnail pixels do not match the video dimensions.");

        const int byteCount = Width * Height * 4;
        var pixels = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            pixels.AsSpan(0, byteCount).Clear();
            for (var index = 3; index < byteCount; index += 4) pixels[index] = byte.MaxValue;
            var scale = Math.Min((double)Width / frame.Width, (double)Height / frame.Height);
            var width = Math.Max(1, (int)Math.Round(frame.Width * scale));
            var height = Math.Max(1, (int)Math.Round(frame.Height * scale));
            var left = (Width - width) / 2;
            var top = (Height - height) / 2;
            var source = frame.Pixels.Span;
            for (var y = 0; y < height; y++)
            {
                var sourceY = Math.Min(frame.Height - 1, (int)((y + .5) * frame.Height / height));
                for (var x = 0; x < width; x++)
                {
                    var sourceX = Math.Min(frame.Width - 1, (int)((x + .5) * frame.Width / width));
                    var sourceOffset = sourceY * frame.Stride + sourceX * 4;
                    var targetOffset = ((top + y) * Width + left + x) * 4;
                    pixels[targetOffset] = source[sourceOffset + (frame.Format == VideoPixelFormat.Rgba32 ? 2 : 0)];
                    pixels[targetOffset + 1] = source[sourceOffset + 1];
                    pixels[targetOffset + 2] = source[sourceOffset + (frame.Format == VideoPixelFormat.Rgba32 ? 0 : 2)];
                }
            }

            var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pin.AddrOfPinnedObject(),
                    new PixelSize(Width, Height), new Vector(96, 96), Width * 4);
            }
            finally
            {
                pin.Free();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }
}
