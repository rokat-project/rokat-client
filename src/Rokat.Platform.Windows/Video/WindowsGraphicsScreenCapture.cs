using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Frames;
using Rokat.Platform.Windows.Shell;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using WinRT;

namespace Rokat.Platform.Windows.Video;

/// <summary>Captures selected Win32 windows or monitors through a free-threaded WGC pool and D3D11 staging texture.</summary>
public sealed partial class WindowsGraphicsScreenCapture : BoundedVideoCapture, IScreenCapture, ICaptureCapabilityProvider,
    IScreenCaptureProfileControl, IScreenCaptureSourceInfo, IVideoCaptureDemandControl
{
    private MediaVideoFormat _profile;
    private readonly Action<Exception>? _reportGpuFallback;
    private readonly Action<Guid, string, WindowsCaptureBorderDiagnostic>? _reportCaptureBorder;
    private readonly Action<Guid, string, WindowsScreenCaptureTimingSample>? _reportCaptureTiming;
    private int _framePreparationEnabled = 1;
    private ScreenCaptureTarget? _captureTarget;

    public void SetFramePreparationEnabled(bool enabled)
    {
        Volatile.Write(ref _framePreparationEnabled, enabled ? 1 : 0);
    }

    public void SetCaptureTarget(ScreenCaptureTarget? target)
    {
        if (target?.FramesPerSecond is < 1 or > 60 || target?.Size is { Width: < 1 } or { Height: < 1 })
            throw new ArgumentOutOfRangeException(nameof(target));
        Volatile.Write(ref _captureTarget, target);
    }

    public WindowsGraphicsScreenCapture(int queueCapacity = 2, int maxFramesPerSecond = 30,
        Action<Exception>? reportGpuFallback = null,
        Action<Guid, string, WindowsCaptureBorderDiagnostic>? reportCaptureBorder = null,
        Action<Guid, string, WindowsScreenCaptureTimingSample>? reportCaptureTiming = null) : base(queueCapacity)
    {
        if (maxFramesPerSecond is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(maxFramesPerSecond));
        _profile = new MediaVideoFormat(1920, 1080, maxFramesPerSecond);
        _reportGpuFallback = reportGpuFallback;
        _reportCaptureBorder = reportCaptureBorder;
        _reportCaptureTiming = reportCaptureTiming;
    }

    private static bool IsSupportedInCurrentSession()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or NotSupportedException)
        {
            // A non-interactive Windows session can fail the WinRT probe instead of returning false.
            return false;
        }
    }

    public CaptureCapability Capability => IsSupportedInCurrentSession()
        ? new CaptureCapability(CaptureSupport.Supported,
            "Windows Graphics Capture, configurable pooled BGRA up to 3840 × 2160 at 60 fps when the selected source supports it, free-threaded pool of two frames.")
        : new CaptureCapability(CaptureSupport.Unsupported,
            "Windows Graphics Capture is unavailable in this Windows session.");

    protected override unsafe Task<IReadOnlyList<CaptureSource>> GetSourcesCoreAsync(
        CancellationToken cancellationToken)
    {
        return Task.Run<IReadOnlyList<CaptureSource>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Capability.Support != CaptureSupport.Supported) return [];
            var result = new List<CaptureSource>();
            if (!PInvoke.EnumDisplayMonitors(default, null, (monitor, _, _, _) =>
                {
                    result.Add(new CaptureSource($"monitor:{(nint)monitor:X}", $"Screen {result.Count + 1}"));
                    return true;
                }, default)) throw new InvalidOperationException("Windows monitor enumeration failed.");
            if (!PInvoke.EnumWindows((window, _) =>
                {
                    Span<char> title = stackalloc char[512];
                    var length = ReadEligibleWindowTitle(window, title);
                    if (length > 0)
                        result.Add(new CaptureSource($"window:{(nint)window:X}", title[..length].ToString()));
                    return true;
                }, default))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(),
                    "Windows window enumeration failed.");
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);
    }

    internal static int ReadEligibleWindowTitle(HWND window, Span<char> title)
    {
        if (!PInvoke.IsWindowVisible(window)) return 0;
        PInvoke.GetWindowThreadProcessId(window, out var processId);
        return processId == Environment.ProcessId ? 0 : PInvoke.GetWindowText(window, title);
    }

    public static uint? GetWindowProcessId(string sourceId)
    {
        if (!TryParseSource(sourceId, out var handle, out var isWindow) || !isWindow ||
            !PInvoke.IsWindow(new HWND(handle))) return null;
        PInvoke.GetWindowThreadProcessId(new HWND(handle), out var processId);
        return processId == 0 ? null : processId;
    }

    public Task<ScreenCaptureSourceInfo> GetSourceInfoAsync(string sourceId,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Capability.Support != CaptureSupport.Supported)
                throw new PlatformNotSupportedException(Capability.Description);
            if (!TryParseSource(sourceId, out var handle, out var isWindow))
                throw new ArgumentException("Unknown WGC source.", nameof(sourceId));
            if (isWindow && !PInvoke.IsWindow(new HWND(handle))) throw new VideoCaptureSourceClosedException();
            var item = Native.CreateCaptureItem(handle, isWindow);
            var size = item.Size;
            ValidateSize(size);
            cancellationToken.ThrowIfCancellationRequested();
            return new ScreenCaptureSourceInfo(size.Width, size.Height, isWindow);
        }, cancellationToken);
    }

    public Task<MediaVideoFormat> ConfigureAsync(string sourceId, MediaVideoFormat profile,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(profile);
            profile.Validate();
            cancellationToken.ThrowIfCancellationRequested();
            if (profile.Width > 3840 || profile.Height > 2160)
                throw new ArgumentOutOfRangeException(nameof(profile), "Screen sharing supports up to 3840 × 2160.");
            if (Capability.Support != CaptureSupport.Supported)
                throw new PlatformNotSupportedException(Capability.Description);
            if (!TryParseSource(sourceId, out var handle, out var isWindow))
                throw new ArgumentException("WGC requires an enumerated window: or monitor: source.", nameof(sourceId));
            if (isWindow && !PInvoke.IsWindow(new HWND(handle))) throw new VideoCaptureSourceClosedException();
            var item = Native.CreateCaptureItem(handle, isWindow);
            var size = item.Size;
            ValidateProfileSize(size, isWindow, profile);
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _profile, profile);
            // Report the exact dimensions used by both readback paths, including
            // native small windows whose odd dimensions do not require scaling.
            var (width, height) = VideoFrameScaler.FitSize(size.Width, size.Height, profile.Width, profile.Height);
            return profile with { Width = width, Height = height };
        }, cancellationToken);
    }

    protected override async IAsyncEnumerable<VideoFrame> CaptureCoreAsync(string sourceId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var profile = Volatile.Read(ref _profile);
        var maximumFrameRate = profile.FramesPerSecond ?? 30;
        if (Capability.Support != CaptureSupport.Supported)
            throw new PlatformNotSupportedException(Capability.Description);
        if (!TryParseSource(sourceId, out var handle, out var isWindow))
            throw new ArgumentException("WGC requires an enumerated window: or monitor: source.", nameof(sourceId));
        if (isWindow && !PInvoke.IsWindow(new HWND(handle))) throw new VideoCaptureSourceClosedException();
        var captureId = Guid.NewGuid();
        var sourceKind = isWindow ? "Window" : "Monitor";
        var reportTiming = _reportCaptureTiming;
        var timing = reportTiming is null ? null : new WindowsScreenCaptureTiming();

        await WindowsCaptureBorder.RequestAccessAsync(ReportBorder, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
        using var context = device.ImmediateContext;
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        using var winrtDevice = Native.CreateWinRtDevice(dxgi.NativePointer);
        var item = Native.CreateCaptureItem(handle, isWindow);
        var size = item.Size;
        ValidateProfileSize(size, isWindow, profile);
        Direct3D11CaptureFramePool? pool = null;
        GraphicsCaptureSession? session = null;
        var poolSubscribed = false;
        var itemSubscribed = false;
        var arrived = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        D3D11ScreenReadback? readback = null;
        D3D11FrameResizer? resizer = null;
        var gpuResizeUnavailable = false;
        (int Width, int Height) preparedSize = default;
        var refreshPending = false;
        VideoFrame? cached = null;
        var resumingReadback = false;
        Direct3D11CaptureFrame? pending = null;
        var clock = new Stopwatch();
        var nextFrameDue = TimeSpan.Zero;
        var appliedFrameRate = maximumFrameRate;
        var frameInterval = TimeSpan.FromSeconds(1d / appliedFrameRate);
        var timingTolerance = TimeSpan.FromMilliseconds(1);
        var wasPreparingFrames = false;
        var nextDisplayRequest = TimeSpan.Zero;
        WindowsDisplayRequest? displayRequest = null;

        try
        {
            var initialSession = OpenCapture();
            item.Closed += OnClosed;
            itemSubscribed = true;
            // A minimized/static window may stop producing callbacks. Detect destruction even if its final WGC event is delayed.
            await using var sourceWatch = new Timer(_ =>
            {
                if (isWindow && !PInvoke.IsWindow(new HWND(handle)))
                    arrived.Writer.TryComplete(new VideoCaptureSourceClosedException());
            }, null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
            // Supply cached frames on a still desktop, including for late subscribers and PLI.
            var maximumTick = TimeSpan.FromMilliseconds(Math.Ceiling(1000d / maximumFrameRate));
            await using var frameTicks = new Timer(_ => arrived.Writer.TryWrite(true), null, maximumTick, maximumTick);
            // Capture, publication and preview release pixels on different workers.
            // Shared pools would leave a frame-sized cache on each of those threads.
            using var scaledPixels = new VideoFrameMemoryPool();
            clock.Start();
            // Apply the preference even after denied access: Windows enforces policy
            // itself and can honor this value if permission changes during capture.
            WindowsCaptureBorder.TryDisable(initialSession, "InitialSession", ReportBorder);
            initialSession.StartCapture();
            while (await arrived.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (arrived.Reader.TryRead(out _))
                {
                }

                var target = Volatile.Read(ref _captureTarget);
                // Only a requested remote publication supplies a target. Local preview alone
                // can still require pixels but must allow the display to time out.
                UpdateDisplayRequest(target is not null);
                var targetFrameRate = Math.Min(target?.FramesPerSecond ?? maximumFrameRate, maximumFrameRate);
                if (targetFrameRate != appliedFrameRate)
                {
                    var newInterval = TimeSpan.FromSeconds(1d / targetFrameRate);
                    if (nextFrameDue > TimeSpan.Zero) nextFrameDue += newInterval - frameInterval;
                    frameInterval = newInterval;
                    appliedFrameRate = targetFrameRate;
                    var tickInterval = TimeSpan.FromMilliseconds(Math.Ceiling(frameInterval.TotalMilliseconds));
                    frameTicks.Change(tickInterval, tickInterval);
                }

                // Leave fresh native frames in the pool until the output deadline.
                // Discarding an early update lets the timer repeat stale cached pixels
                // and advance the deadline ahead of subsequent compositor updates.
                var remaining = nextFrameDue - clock.Elapsed;
                // An empty pipeline can submit the first copy after a restart immediately.
                // With no cached or staged pixels this iteration cannot emit an early frame.
                var waitedForDeadline = remaining > timingTolerance &&
                                        (cached is not null || readback?.HasPending == true);
                if (waitedForDeadline)
                    await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                var wake = timing is null ? TimeSpan.Zero : clock.Elapsed;
                var measureDeadlines = false;
                if (timing is not null)
                {
                    var preparingFrames = Volatile.Read(ref _framePreparationEnabled) != 0;
                    if (timing.TakeSample(wake, appliedFrameRate) is { } sample &&
                        (preparingFrames || sample.FreshFrames > 0 || sample.CachedFrames > 0))
                        reportTiming!(captureId, sourceKind, sample);
                    measureDeadlines = wasPreparingFrames && preparingFrames;
                    wasPreparingFrames = preparingFrames;
                    if (measureDeadlines) timing.RecordWake(wake - nextFrameDue);
                }
                var frame = pool!.TryGetNextFrame() ?? pending;
                SizeInt32? changedSize = null;
                VideoFrame? captured = null;
                try
                {
                    var previouslyPending = pending;
                    pending = null;
                    if (!ReferenceEquals(frame, previouslyPending)) previouslyPending?.Dispose();
                    var adaptiveSize = profile.UseCpuScreenProcessing || gpuResizeUnavailable ? null : target?.Size;
                    var desiredSize = VideoFrameScaler.FitSize(size.Width, size.Height,
                        Math.Min(profile.Width, adaptiveSize?.Width ?? profile.Width),
                        Math.Min(profile.Height, adaptiveSize?.Height ?? profile.Height));
                    if (desiredSize != preparedSize)
                    {
                        ReleaseReadbackResources();
                        preparedSize = desiredSize;
                    }

                    if (frame is not null)
                    {
                        while (pool.TryGetNextFrame() is { } newer)
                        {
                            timing?.SupersededSurface();
                            var previous = frame;
                            frame = newer;
                            previous.Dispose();
                        }
                    }

                    var preparing = Volatile.Read(ref _framePreparationEnabled) != 0;
                    if (!preparing && cached is not null)
                    {
                        readback?.Dispose();
                        readback = null;
                        pending = frame;
                        resumingReadback = true;
                        frame = null;
                        continue;
                    }

                    if (frame is not null)
                    {
                        var currentSize = frame.ContentSize;
                        if (currentSize.Width <= 0 || currentSize.Height <= 0) continue;
                        ValidateSize(currentSize);
                        if (currentSize.Width != size.Width || currentSize.Height != size.Height)
                            changedSize = currentSize;
                    }

                    if (changedSize is null)
                    {
                        // Read the previous surface before submitting today's copy. The WGC timer
                        // also drains the last staged surface when the desktop stops changing.
                        captured = readback?.TryRead(clock.Elapsed, scaledPixels, profile, timing);

                        if (frame is not null && readback?.IsFull == true)
                        {
                            timing?.ReadbackQueueDrop();
                        }
                        else if (frame is not null)
                        {
                            var readbackStarted = timing is null ? 0 : Stopwatch.GetTimestamp();
                            using var texture = Native.GetTexture(frame.Surface);
                            var readbackSource = texture;
                            var readbackSize = size;
                            var (width, height) = desiredSize;
                            if (!profile.UseCpuScreenProcessing && !gpuResizeUnavailable &&
                                (width != size.Width || height != size.Height))
                                try
                                {
                                    resizer ??= new D3D11FrameResizer(device, context, size.Width, size.Height,
                                        width, height);
                                    readbackSource = resizer.Resize(texture);
                                    readbackSize = new SizeInt32 { Width = width, Height = height };
                                }
                                catch (Exception error) when (CanUseCpuScaling(error) && device.DeviceRemovedReason.Success)
                                {
                                    gpuResizeUnavailable = true;
                                    ReleaseReadbackResources();
                                    if (_reportGpuFallback is not null) _reportGpuFallback(error);
                                    else
                                        Trace.TraceWarning(
                                            "Screen GPU downscale unavailable; CPU scaling active. ErrorType={0} HResult={1}",
                                            error.GetType().Name, error.HResult);
                                }

                            readback ??= new D3D11ScreenReadback(device, context, readbackSize);
                            readback.Queue(readbackSource, timing, readbackStarted);
                        }
                        else if (captured is null && readback?.HasPending != true && !refreshPending &&
                                 cached is not null && (cached.Width, cached.Height) != desiredSize)
                        {
                            // A static window may produce no new frames after a capture ceiling change.
                            RestartCapture("ReadbackResize");
                            refreshPending = true;
                        }
                    }
                }
                catch
                {
                    captured?.Dispose();
                    throw;
                }
                finally
                {
                    frame?.Dispose();
                }

                if (changedSize is { } replacementSize)
                {
                    // The staged copy still contains a complete frame at the previous size.
                    // Preserve it so consecutive resizes can continue delivering fresh pixels.
                    using var completed = readback?.TryRead(clock.Elapsed, scaledPixels, profile, timing);
                    var previous = cached;
                    cached = null;
                    previous?.Dispose();
                    size = replacementSize;
                    // Recreate alone can consume the only compositor update from a
                    // static resized window. Restart WGC to request its current pixels.
                    RestartCapture("ResizeSession");
                    // Retry the nonblocking map once after the restart gave the GPU time to finish.
                    using var retry = completed is null
                        ? readback?.TryRead(clock.Elapsed, scaledPixels, profile, timing)
                        : null;
                    ReleaseReadbackResources();
                    if ((completed ?? retry) is { } last)
                    {
                        var lastTimestamp = clock.Elapsed;
                        AdvanceFrameDeadline(wake, measureDeadlines, waitedForDeadline);
                        yield return last.Retain(lastTimestamp, appliedFrameRate);
                    }
                    continue;
                }

                if (captured is not null)
                {
                    resumingReadback = false;
                    var previous = cached;
                    cached = captured;
                    refreshPending = false;
                    previous?.Dispose();
                }
                // After idle capture, a one-shot preview must wait for the queued surface.
                // Repeating stale cached pixels would immediately shut readback down again.
                else if (cached is null || resumingReadback && readback?.HasPending == true ||
                         clock.Elapsed + timingTolerance < nextFrameDue)
                {
                    continue;
                }
                else
                {
                    resumingReadback = false;
                    timing?.CachedFrame();
                }

                var timestamp = clock.Elapsed;
                AdvanceFrameDeadline(wake, measureDeadlines, waitedForDeadline);
                yield return cached.Retain(timestamp, appliedFrameRate);
            }
        }
        finally
        {
            using var closingDisplayRequest = displayRequest;
            using var closingCached = cached;
            using var closingPending = pending;
            try
            {
                if (itemSubscribed) item.Closed -= OnClosed;
            }
            finally
            {
                try
                {
                    CloseCapture();
                }
                finally
                {
                    ReleaseReadbackResources();
                }
            }
        }
        yield break;

        void UpdateDisplayRequest(bool requested)
        {
            if (!requested)
            {
                displayRequest?.Dispose();
                displayRequest = null;
                nextDisplayRequest = TimeSpan.Zero;
                return;
            }

            // Windows can cancel the request on manual sleep without invalidating the handle.
            // Renew on the capture worker, which also runs without a window message loop.
            var now = clock.Elapsed;
            if (now < nextDisplayRequest) return;
            nextDisplayRequest = now + TimeSpan.FromSeconds(30);
            try
            {
                var previous = displayRequest;
                displayRequest = WindowsDisplayRequest.Acquire("Rokat screen sharing");
                previous?.Dispose();
            }
            catch (Win32Exception error)
            {
                Trace.TraceWarning("Could not keep the display on while sharing. Error={0}", error.NativeErrorCode);
            }
        }

        void ReportBorder(WindowsCaptureBorderDiagnostic diagnostic)
        {
            _reportCaptureBorder?.Invoke(captureId, sourceKind, diagnostic);
        }

        void OnFrameArrived(Direct3D11CaptureFramePool _, object args)
        {
            timing?.FrameArrived();
            arrived.Writer.TryWrite(true);
        }

        void OnClosed(GraphicsCaptureItem _, object args)
        {
            arrived.Writer.TryComplete(new VideoCaptureSourceClosedException());
        }

        GraphicsCaptureSession OpenCapture()
        {
            var openedPool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            pool = openedPool;
            var openedSession = openedPool.CreateCaptureSession(item);
            session = openedSession;
            openedPool.FrameArrived += OnFrameArrived;
            poolSubscribed = true;
            return openedSession;
        }

        void CloseCapture()
        {
            using var closingPool = pool;
            using var closingSession = session;
            pool = null;
            session = null;
            if (!poolSubscribed) return;

            poolSubscribed = false;
            closingPool!.FrameArrived -= OnFrameArrived;
        }

        void RestartCapture(string reason)
        {
            CloseCapture();
            var replacementSession = OpenCapture();
            WindowsCaptureBorder.TryDisable(replacementSession, reason, ReportBorder);
            replacementSession.StartCapture();
        }

        void ReleaseReadbackResources()
        {
            using var closingReadback = readback;
            using var closingResizer = resizer;
            readback = null;
            resizer = null;
        }

        void AdvanceFrameDeadline(TimeSpan wake, bool measureDeadlines, bool waitedForDeadline)
        {
            // Keep the configured cadence anchored to planned deadlines. Starting
            // the next interval after GPU readback would skip alternate source frames.
            nextFrameDue += frameInterval;
            if (!(nextFrameDue <= clock.Elapsed)) return;

            var overdueTicks = (clock.Elapsed - nextFrameDue).Ticks;
            var missedIntervals = overdueTicks / frameInterval.Ticks + 1;
            if (measureDeadlines && timing is not null)
            {
                var missedBeforeReadback = wake >= nextFrameDue
                    ? Math.Min((wake - nextFrameDue).Ticks / frameInterval.Ticks + 1, missedIntervals)
                    : 0;
                timing.MissDeadlines(missedIntervals, missedBeforeReadback, waitedForDeadline);
            }
            nextFrameDue += TimeSpan.FromTicks(checked(missedIntervals * frameInterval.Ticks));
        }
    }

    private static bool CanUseCpuScaling(Exception error)
    {
        return error is SharpGen.Runtime.SharpGenException or COMException
            or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;
    }

    private static void ValidateSize(SizeInt32 size)
    {
        if (size.Width is < 1 or > 7680 || size.Height is < 1 or > 4320)
            throw new NotSupportedException("Capture dimensions exceed the 7680 × 4320 frame budget.");
    }

    private static void ValidateProfileSize(SizeInt32 size, bool isWindow, MediaVideoFormat profile)
    {
        ValidateSize(size);
        // Window profiles are ceilings, so small windows may retain their native size.
        if (!isWindow && (profile.Width > size.Width || profile.Height > size.Height))
            throw new ScreenCaptureProfileUnavailableException(profile, size.Width, size.Height);
    }

    internal static bool TryParseSource(string id, out nint handle, out bool isWindow)
    {
        isWindow = id.StartsWith("window:", StringComparison.Ordinal);
        var prefix = isWindow ? "window:" : "monitor:";
        if (id.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(id[prefix.Length..], NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                out var value) && value != 0)
        {
            handle = new nint(value);
            return true;
        }

        handle = nint.Zero;
        return false;
    }

    /// <summary>Bridges the documented Win32 capture and Direct3D WinRT interop interfaces without a UI dispatcher.</summary>
    private static partial class Native
    {
        private static readonly Guid CaptureInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
        private static readonly Guid CaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        private static readonly Guid DxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

        private static readonly Guid Texture = typeof(ID3D11Texture2D).GUID;

        // Call the borrowed CsWinRT factory through its ABI without creating a second COM owner.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateItem(nint self, nint handle, in Guid iid, out nint item);

        // Transfer the raw texture result from the CsWinRT surface directly to Vortice.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetInterface(nint self, in Guid iid, out nint result);

        internal static GraphicsCaptureItem CreateCaptureItem(nint handle, bool window)
        {
            using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", CaptureInterop);
            var function = Marshal.GetDelegateForFunctionPointer<CreateItem>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory.ThisPtr), (window ? 3 : 4) * nint.Size));
            Marshal.ThrowExceptionForHR(function(factory.ThisPtr, handle, CaptureItem, out var pointer));
            try
            {
                return MarshalInterface<GraphicsCaptureItem>.FromAbi(pointer);
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }

        internal static IDirect3DDevice CreateWinRtDevice(nint dxgi)
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDxgiDevice(dxgi, out var pointer));
            try
            {
                return MarshalInterface<IDirect3DDevice>.FromAbi(pointer);
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }

        internal static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
        {
            var iid = DxgiAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)surface).NativeObject.ThisPtr, in iid,
                out var access));
            try
            {
                var function = Marshal.GetDelegateForFunctionPointer<GetInterface>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(access), 3 * nint.Size));
                Marshal.ThrowExceptionForHR(function(access, Texture, out var texture));
                return new ID3D11Texture2D(texture);
            }
            finally
            {
                Marshal.Release(access);
            }
        }

        // Preserve Vortice/CsWinRT ownership across the raw Direct3D interop boundary.
        [LibraryImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
        private static partial int CreateDirect3D11DeviceFromDxgiDevice(nint dxgi, out nint device);
    }
}
