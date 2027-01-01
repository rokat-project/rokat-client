using System.Security.Cryptography;
using System.Text;
using FlashCap;
using Rokat.Media.Diagnostics;
using Rokat.Media.Frames;
using Rokat.Media.Video;
#if ROKAT_NATIVE_AOT
using CameraDevices = FlashCap.Devices.MediaFoundationDevices;
#else
using CameraDevices = FlashCap.CaptureDevices;
#endif

namespace Rokat.Media.Capture;

/// <summary>
/// Camera adapter backed by FlashCap raw RGB and its built-in YUV conversion, with bounded owned BGRA frames.
/// </summary>
public sealed class FlashCapCameraCapture : BoundedVideoCapture, ICameraCapture, ICaptureCapabilityProvider,
    IVideoFramePreparationControl
{
    private readonly CameraDevices _devices;
    private readonly Lock _sync = new();
    private readonly int _maximumWidth;
    private readonly int _maximumHeight;
    private readonly int _maximumFramesPerSecond;
    private int _preparationEnabled = 1;
    private Dictionary<string, CaptureDeviceDescriptor> _descriptors = new(StringComparer.Ordinal);

    public FlashCapCameraCapture(int queueCapacity = 2, int maximumWidth = 1280, int maximumHeight = 720,
        int maximumFramesPerSecond = 30)
        : base(queueCapacity)
    {
        if (maximumWidth is < 1 or > 1280 || maximumHeight is < 1 or > 720 || maximumFramesPerSecond is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(maximumWidth),
                "Camera profiles must fit 1280 × 720 at no more than 30 fps.");
        _maximumWidth = maximumWidth;
        _maximumHeight = maximumHeight;
        _maximumFramesPerSecond = maximumFramesPerSecond;
#if ROKAT_NATIVE_AOT
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("Native AOT camera capture requires Windows 10 build 19041 or later.");
#endif
        _devices = new CameraDevices();
    }

    public CaptureCapability Capability { get; } = new(
        CaptureSupport.Supported,
        "FlashCap RGB/YUV conversion to pooled BGRA, fitted within 1280 × 720 and at most 30 fps.");

    public void SetFramePreparationEnabled(bool enabled) => Volatile.Write(ref _preparationEnabled, enabled ? 1 : 0);

    protected override Task<IReadOnlyList<CaptureSource>> GetSourcesCoreAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var entries = _devices.EnumerateDescriptors()
                .Where(static descriptor => descriptor.Characteristics.Any(IsSupportedCharacteristic))
                .Select(descriptor => (Id: GetStableSourceId(descriptor), Descriptor: descriptor))
                .ToArray();
            lock (_sync)
            {
                _descriptors = entries.ToDictionary(static item => item.Id, static item => item.Descriptor,
                    StringComparer.Ordinal);
            }

            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<CaptureSource> sources = (CaptureSource[])[.. entries
                .Select(static item => new CaptureSource(item.Id, item.Descriptor.Name))];
            return sources;
        }, cancellationToken);
    }

    private static string GetStableSourceId(CaptureDeviceDescriptor descriptor)
    {
        // Enumeration order changes when a camera is unplugged. A selected camera
        // must not silently become a different device occupying the old index.
        var identity = $"{descriptor.DeviceType}:{descriptor.Identity}";
        return "flashcap:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    protected override async Task ProduceFramesAsync(string sourceId, Action<VideoFrame> publish,
        CancellationToken cancellationToken)
    {
        CaptureDeviceDescriptor descriptor;
        lock (_sync)
        {
            if (!_descriptors.TryGetValue(sourceId, out descriptor!))
                throw new ArgumentException($"Camera source '{sourceId}' is not available.", nameof(sourceId));
        }

        var characteristics = SelectCharacteristic(descriptor.Characteristics);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CaptureDevice? device = null;
        var cadence = new VideoFrameCadence();
        var frameSync = new Lock();
        var hasPreparedFrame = false;
        try
        {
            device = await descriptor.OpenAsync(
                characteristics,
                TranscodeFormats.Auto,
                false,
                2,
                scope =>
                {
                    try
                    {
                        lock (frameSync)
                        {
                            // Keep the first frame for startup even when there is no current demand.
                            if (cancellationToken.IsCancellationRequested ||
                                (hasPreparedFrame && Volatile.Read(ref _preparationEnabled) == 0))
                                return Task.CompletedTask;
                            if (!cadence.TryTake(scope.Buffer.Timestamp, _maximumFramesPerSecond))
                                return Task.CompletedTask;
                            var frame = ConvertFrame(scope.Buffer, characteristics);
                            hasPreparedFrame = true;
                            publish(frame);
                        }
                    }
                    catch (Exception error)
                    {
                        failed.TrySetException(error);
                    }

                    return Task.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);

            await device.StartAsync(cancellationToken).ConfigureAwait(false);
            await failed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (device is not null)
            {
                try
                {
                    await device.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    System.Diagnostics.Debug.WriteLine($"Camera stop failed during cleanup: {error}");
                    ClientFailureDiagnostics.Record(error, "Camera.DeviceCleanup", stage: "Stop");
                }

                await device.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool IsSupportedCharacteristic(VideoCharacteristics characteristic)
    {
        return characteristic is
        {
            PixelFormat: PixelFormats.RGB32 or PixelFormats.ARGB32 or PixelFormats.YUYV or PixelFormats.UYVY
            or PixelFormats.NV12, Width: > 0, Height: > 0
        };
    }

    private VideoCharacteristics SelectCharacteristic(IReadOnlyList<VideoCharacteristics> characteristics)
    {
        var selected = characteristics
            .Where(IsSupportedCharacteristic)
            .OrderBy(c => c.Width > _maximumWidth || c.Height > _maximumHeight)
            .ThenBy(c => (double)c.FramesPerSecond > _maximumFramesPerSecond)
            .ThenBy(c => Math.Abs(c.Width - _maximumWidth) + Math.Abs(c.Height - _maximumHeight))
            .ThenBy(c => Math.Abs((double)c.FramesPerSecond - _maximumFramesPerSecond))
            .FirstOrDefault();
        return selected ?? throw new NotSupportedException("The camera does not expose a supported raw RGB/YUV mode.");
    }

    private VideoFrame ConvertFrame(PixelBuffer buffer, VideoCharacteristics characteristics)
    {
        var image = buffer.ReferImage();
        return BmpFrameScaler.Convert(image.AsSpan(), buffer.Timestamp, _maximumWidth, _maximumHeight,
            characteristics.Width, characteristics.Height);
    }

    /// <summary>Converts a borrowed 24/32-bit FlashCap bitmap directly into fitted, owned top-down BGRA pixels.</summary>
    public static VideoFrame ConvertBitmapFrame(ReadOnlySpan<byte> image, TimeSpan timestamp,
        int maximumWidth = int.MaxValue, int maximumHeight = int.MaxValue)
    {
        return BmpFrameScaler.Convert(image, timestamp, maximumWidth, maximumHeight);
    }
}
