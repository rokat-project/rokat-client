using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Frames;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.Xps;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Rokat.Platform.Windows.Video;

/// <summary>Samples small private Win32 source thumbnails without starting WGC sessions or adding capture borders to other windows.</summary>
public sealed class WindowsSourcePreviewCapture : BoundedVideoCapture, ICaptureCapabilityProvider,
    IScreenCaptureSourceInfo, IScreenCaptureProfileControl, ILocalVideoPreviewCapture
{
    private const int PreviewWidth = 320;
    private const int PreviewHeight = 180;
    private static readonly SemaphoreSlim NativeSlots = new(4, 4);
    private readonly WindowsGraphicsScreenCapture _discovery = new();
    public CaptureCapability Capability => _discovery.Capability;

    protected override Task<IReadOnlyList<CaptureSource>> GetSourcesCoreAsync(CancellationToken cancellationToken)
    {
        return _discovery.GetSourcesAsync(cancellationToken);
    }

    public Task<ScreenCaptureSourceInfo> GetSourceInfoAsync(string sourceId,
        CancellationToken cancellationToken = default)
    {
        return _discovery.GetSourceInfoAsync(sourceId, cancellationToken);
    }

    public Task<MediaVideoFormat> ConfigureAsync(string sourceId, MediaVideoFormat profile,
        CancellationToken cancellationToken = default)
    {
        return _discovery.ConfigureAsync(sourceId, profile, cancellationToken);
    }

    public void ValidatePreviewSource(string sourceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!WindowsGraphicsScreenCapture.TryParseSource(sourceId, out var handle, out var window))
            throw new VideoCaptureSourceClosedException();
        if (window)
        {
            var hwnd = new HWND(handle);
            Span<char> title = stackalloc char[512];
            if (PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT) != hwnd ||
                WindowsGraphicsScreenCapture.ReadEligibleWindowTitle(hwnd, title) <= 0)
                throw new VideoCaptureSourceClosedException();
        }
        else
        {
            var rectangle = GetMonitorRectangle(handle);
            var width = rectangle.right - rectangle.left;
            var height = rectangle.bottom - rectangle.top;
            if (width < PreviewWidth || height < PreviewHeight)
                throw new ScreenCaptureProfileUnavailableException(new MediaVideoFormat(PreviewWidth, PreviewHeight, 5),
                    width, height);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    protected override async IAsyncEnumerable<VideoFrame> CaptureCoreAsync(string sourceId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var timestamp = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await NativeSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
            // PrintWindow calls into the source application. An unresponsive app
            // must not block the picker; its native owner remains bounded until
            // the call returns and releases every GDI object in its own finally.
            var snapshot = Task.Run(() =>
            {
                try
                {
                    return Snapshot(sourceId, timestamp.Elapsed);
                }
                finally
                {
                    NativeSlots.Release();
                }
            }, CancellationToken.None);
            VideoFrame frame;
            try
            {
                frame = await snapshot.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                _ = snapshot.ContinueWith(task =>
                {
                    if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    else _ = task.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }

            yield return frame;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    protected override ValueTask DisposeCoreAsync()
    {
        return _discovery.DisposeAsync();
    }

    private static unsafe VideoFrame Snapshot(string sourceId, TimeSpan timestamp)
    {
        if (!WindowsGraphicsScreenCapture.TryParseSource(sourceId, out var handle, out var window))
            throw new ArgumentException("Unknown preview source.", nameof(sourceId));
        RECT rectangle;
        if (window)
        {
            if (!PInvoke.IsWindow(new HWND(handle)) || !PInvoke.GetWindowRect(new HWND(handle), out rectangle))
                throw new VideoCaptureSourceClosedException();
            if (PInvoke.IsIconic(new HWND(handle)))
                throw new NotSupportedException("A minimized window does not provide preview pixels.");
        }
        else
        {
            rectangle = GetMonitorRectangle(handle);
        }

        var width = rectangle.right - rectangle.left;
        var height = rectangle.bottom - rectangle.top;
        if (width is < 1 or > 7680 || height is < 1 or > 4320)
            throw new NotSupportedException("Invalid preview dimensions.");
        var scale = Math.Min(1d, Math.Min((double)PreviewWidth / width, (double)PreviewHeight / height));
        var outputWidth = Math.Max(1, (int)Math.Floor(width * scale));
        var outputHeight = Math.Max(1, (int)Math.Floor(height * scale));
        var screen = PInvoke.GetDC();
        if (screen.IsNull) throw new InvalidOperationException("Desktop pixels are unavailable.");
        // GetDC borrows a desktop DC (ReleaseDC); compatible DCs/bitmaps are
        // owned by this sampling thread. Selected objects must be restored first.
        HDC sourceDc = default, outputDc = default;
        HGDIOBJ oldSource = default, oldOutput = default;
        DeleteObjectSafeHandle? sourceBitmapOwner = null, outputBitmapOwner = null;
        try
        {
            outputDc = PInvoke.CreateCompatibleDC(screen);
            outputBitmapOwner = PInvoke.CreateCompatibleBitmap_SafeHandle(screen, outputWidth, outputHeight);
            var outputBitmap = new HBITMAP((void*)outputBitmapOwner.DangerousGetHandle());
            if (outputDc.IsNull || outputBitmap.IsNull)
                throw new InvalidOperationException("Preview surface is unavailable.");
            oldOutput = PInvoke.SelectObject(outputDc, outputBitmap);
            if (oldOutput.IsNull || (nint)oldOutput.Value == -1)
            {
                oldOutput = default;
                throw new InvalidOperationException("Preview bitmap selection failed.");
            }

            if (PInvoke.SetStretchBltMode(outputDc, STRETCH_BLT_MODE.HALFTONE) == 0)
                throw new InvalidOperationException("Preview sampling mode is unavailable.");
            var pixelsDc = screen;
            var left = rectangle.left;
            var top = rectangle.top;
            if (window)
            {
                sourceDc = PInvoke.CreateCompatibleDC(screen);
                sourceBitmapOwner = PInvoke.CreateCompatibleBitmap_SafeHandle(screen, width, height);
                var sourceBitmap = new HBITMAP((void*)sourceBitmapOwner.DangerousGetHandle());
                if (sourceDc.IsNull || sourceBitmap.IsNull)
                    throw new InvalidOperationException("Window preview surface is unavailable.");
                oldSource = PInvoke.SelectObject(sourceDc, sourceBitmap);
                if (oldSource.IsNull || (nint)oldSource.Value == -1)
                {
                    oldSource = default;
                    throw new InvalidOperationException("Window bitmap selection failed.");
                }

                if (!PInvoke.PrintWindow(new HWND(handle), sourceDc, (PRINT_WINDOW_FLAGS)PInvoke.PW_RENDERFULLCONTENT))
                    throw new NotSupportedException("The window does not provide preview pixels.");
                pixelsDc = sourceDc;
                left = 0;
                top = 0;
            }

            if (!PInvoke.StretchBlt(outputDc, 0, 0, outputWidth, outputHeight, pixelsDc, left, top, width, height,
                    ROP_CODE.SRCCOPY))
                throw new InvalidOperationException("Preview pixels are unavailable.");
            // GetDIBits requires that the bitmap is no longer selected into a DC.
            PInvoke.SelectObject(outputDc, oldOutput);
            oldOutput = default;
            var length = checked(outputWidth * outputHeight * 4);
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                    biWidth = outputWidth,
                    biHeight = -outputHeight,
                    biPlanes = 1,
                    biBitCount = 32,
                    biSizeImage = (uint)length
                }
            };
            var owner = MemoryPool<byte>.Shared.Rent(length);
            try
            {
                // GetDIBits writes synchronously into our owned buffer. Read back
                // directly instead of allocating a second large bitmap per sample.
                using (var pin = owner.Memory.Pin())
                {
                    if (PInvoke.GetDIBits(outputDc, outputBitmap, 0, (uint)outputHeight, pin.Pointer, &info,
                            DIB_USAGE.DIB_RGB_COLORS) != outputHeight)
                        throw new InvalidOperationException("Preview readback failed.");
                }

                var pixels = owner.Memory.Span[..length];
                for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
                return new VideoFrame(owner, length, outputWidth, outputHeight, outputWidth * 4,
                    VideoPixelFormat.Bgra32,
                    timestamp);
            }
            catch
            {
                owner.Dispose();
                throw;
            }
        }
        finally
        {
            if (!oldOutput.IsNull) PInvoke.SelectObject(outputDc, oldOutput);
            if (!oldSource.IsNull) PInvoke.SelectObject(sourceDc, oldSource);
            outputBitmapOwner?.Dispose();
            sourceBitmapOwner?.Dispose();
            if (!outputDc.IsNull) PInvoke.DeleteDC(outputDc);
            if (!sourceDc.IsNull) PInvoke.DeleteDC(sourceDc);
            if (PInvoke.ReleaseDC(default, screen) == 0)
                Trace.TraceWarning("ReleaseDC failed for the source preview screen device context.");
        }
    }

    private static unsafe RECT GetMonitorRectangle(nint handle)
    {
        var monitor = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        return !PInvoke.GetMonitorInfo(new HMONITOR(handle), ref monitor)
            ? throw new VideoCaptureSourceClosedException()
            : monitor.rcMonitor;
    }
}
