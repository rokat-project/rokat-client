using System.Runtime.InteropServices;
using Rokat.GameActivity.Overlay;

namespace Rokat.Platform.Windows.Overlay;

/// <summary>Positions a non-activating layered window and hides it independently of the UI when its game loses foreground.</summary>
public sealed partial class WindowsGameOverlayPlatform : IGameOverlayPlatform
{
    private const int ExtendedStyleIndex = -20;

    private const long TransparentStyle = 0x20,
        ToolWindowStyle = 0x80,
        AppWindowStyle = 0x40000,
        LayeredStyle = 0x80000,
        NoActivateStyle = 0x8000000;

    private const uint NoSize = 0x1,
        NoMove = 0x2,
        NoActivate = 0x10,
        FrameChanged = 0x20,
        ShowWindow = 0x40,
        HideWindow = 0x80,
        AsyncWindowPosition = 0x4000;

    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly NativeMethods.WinEventProcedure _foregroundProcedure;
    private readonly Thread _guard;
    private nint _overlay;
    private GameOverlayTarget? _target;
    private GameOverlayTarget? _validatedTarget;
    private GameOverlayBounds? _presentedBounds;
    private long _foregroundVersion;
    private volatile bool _available;
    private int _disposed;

    public event Action<long>? ForegroundChanged;

    public WindowsGameOverlayPlatform()
    {
        _foregroundProcedure = OnForegroundChanged;
        _guard = new Thread(GuardForeground) { IsBackground = true, Name = "Rokat overlay window guard" };
        _guard.Start();
        _ready.Wait();
    }

    public GameOverlayTarget? GetForegroundTarget()
    {
        var target = ReadForegroundTarget();
        Volatile.Write(ref _validatedTarget, target);
        return target;
    }

    private GameOverlayTarget? ReadForegroundTarget()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_available) return null;
        // Explicit per-monitor awareness keeps this result in physical pixels even
        // when queried from a worker thread or above a DPI-unaware game.
        var previousDpi = NativeMethods.SetThreadDpiAwarenessContext(-4);
        if (previousDpi == 0) return null;
        try
        {
            var foregroundVersion = Volatile.Read(ref _foregroundVersion);
            var window = NativeMethods.GetForegroundWindow();
            if (!IsUsableWindow(window)) return null;
            var threadId = NativeMethods.GetWindowThreadProcessId(window, out var pid);
            if (threadId == 0 ||
                pid is 0 or > int.MaxValue || pid == (uint)Environment.ProcessId) return null;
            if (NativeMethods.GetClientRect(window, out var rect) == 0) return null;
            var topLeft = new NativePoint { X = rect.Left, Y = rect.Top };
            var bottomRight = new NativePoint { X = rect.Right, Y = rect.Bottom };
            if (NativeMethods.ClientToScreen(window, ref topLeft) == 0 ||
                NativeMethods.ClientToScreen(window, ref bottomRight) == 0) return null;
            var width = (long)bottomRight.X - topLeft.X;
            var height = (long)bottomRight.Y - topLeft.Y;
            if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue) return null;
            var monitor = NativeMethods.MonitorFromWindow(window, 0);
            // Monitor DPI, rather than the game's DPI awareness, controls the DIP offsets.
            if (monitor == 0 || NativeMethods.GetDpiForMonitor(monitor, 0, out var dpiX, out _) != 0 || dpiX == 0)
                return null;
            if (NativeMethods.GetForegroundWindow() != window ||
                NativeMethods.GetWindowThreadProcessId(window, out var currentPid) != threadId || currentPid != pid ||
                foregroundVersion != Volatile.Read(ref _foregroundVersion)) return null;
            return new GameOverlayTarget(window, (int)pid, threadId, foregroundVersion,
                new GameOverlayBounds(topLeft.X, topLeft.Y, (int)width, (int)height), dpiX / 96d);
        }
        finally
        {
            _ = NativeMethods.SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    public bool Attach(nint overlayHandle)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_available || overlayHandle == 0 ||
                NativeMethods.IsWindow(overlayHandle) == 0) return false;
            if (_overlay != 0 && _overlay != overlayHandle) HideCore();
            _overlay = overlayHandle;
            _target = null;
            _ = NativeMethods.ShowWindowAsync(_overlay, 0);
            return EnsureInputPassThrough();
        }
    }

    private bool EnsureInputPassThrough()
    {
        const long required = TransparentStyle | ToolWindowStyle | LayeredStyle | NoActivateStyle;
        var current = NativeMethods.GetWindowLongPtr(_overlay, ExtendedStyleIndex).ToInt64();
        var style = (current | required) & ~AppWindowStyle;
        if (current == style) return true;

        Marshal.SetLastPInvokeError(0);
        var previous = NativeMethods.SetWindowLongPtr(_overlay, ExtendedStyleIndex, (nint)style);
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) return false;
        // Preserve per-pixel layering if it already belongs to the rendering backend.
        if ((current & LayeredStyle) == 0 &&
            NativeMethods.SetLayeredWindowAttributes(_overlay, 0, 255, 2) == 0) return false;
        if (NativeMethods.SetWindowPos(_overlay, 0, 0, 0, 0, 0,
                NoSize | NoMove | NoActivate | FrameChanged) == 0) return false;
        var applied = NativeMethods.GetWindowLongPtr(_overlay, ExtendedStyleIndex).ToInt64();
        return (applied & required) == required && (applied & AppWindowStyle) == 0;
    }

    public bool Present(GameOverlayTarget target, GameOverlayBounds bounds)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_available || _overlay == 0 ||
                bounds.Width <= 0 || bounds.Height <= 0 || target != Volatile.Read(ref _validatedTarget) ||
                !IsCurrentTarget(target))
            {
                HideCore();
                return false;
            }

            var previousDpi = NativeMethods.SetThreadDpiAwarenessContext(-4);
            if (previousDpi == 0)
            {
                HideCore();
                return false;
            }

            try
            {
                // Framework show/resize updates can replace extended styles. Restore
                // click-through even when the target and native bounds have not changed.
                if (!EnsureInputPassThrough())
                {
                    HideCore();
                    return false;
                }

                var area = target.ClientBounds;
                var width = Math.Min(bounds.Width, area.Width);
                var height = Math.Min(bounds.Height, area.Height);
                var left = (int)Math.Clamp(bounds.Left, area.Left, (long)area.Left + area.Width - width);
                var top = (int)Math.Clamp(bounds.Top, area.Top, (long)area.Top + area.Height - height);
                var presented = new GameOverlayBounds(left, top, width, height);
                if (_target == target && _presentedBounds == presented &&
                    NativeMethods.IsWindowVisible(_overlay) != 0 && IsOverlayAt(presented)) return true;
                _target = target;
                // HWND_TOPMOST is set only while the validated game owns foreground.
                // No activation or input hooks are involved; layered WS_EX_TRANSPARENT
                // passes pointer input through the complete native window, including opaque pixels.
                if (NativeMethods.SetWindowPos(_overlay, -1, left, top, width, height, NoActivate | ShowWindow) == 0 ||
                    !IsCurrentTarget(target))
                {
                    HideCore();
                    return false;
                }

                _presentedBounds = presented;
                return true;
            }
            finally
            {
                _ = NativeMethods.SetThreadDpiAwarenessContext(previousDpi);
            }
        }
    }

    public void Hide()
    {
        lock (_gate)
        {
            HideCore();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            HideCore();
        }

        _wake.Set();
        _guard.Join();
        _wake.Dispose();
        _ready.Dispose();
        lock (_gate)
        {
            _overlay = 0;
        }
    }

    private void GuardForeground()
    {
        nint hook = 0;
        try
        {
            // Out-of-context WinEvent observation uses this thread's message loop;
            // it installs no code into the game or any other process.
            hook = NativeMethods.SetWinEventHook(3, 3, 0, Marshal.GetFunctionPointerForDelegate(_foregroundProcedure), 0, 0, 0);
            _available = hook != 0;
            _ready.Set();
            while (Volatile.Read(ref _disposed) == 0 && _available)
            {
                while (NativeMethods.PeekMessage(out var message, 0, 0, 0, 1) != 0)
                {
                    _ = NativeMethods.TranslateMessage(in message);
                    _ = NativeMethods.DispatchMessage(in message);
                }

                lock (_gate)
                {
                    if (_target is { } target && !IsCurrentTarget(target))
                        HideCore();
                }

                _wake.WaitOne(25);
            }
        }
        finally
        {
            _available = false;
            _ready.Set();
            lock (_gate)
            {
                HideCore();
            }

            if (hook != 0) _ = NativeMethods.UnhookWinEvent(hook);
            GC.KeepAlive(_foregroundProcedure);
        }
    }

    private void OnForegroundChanged(nint hook, uint eventId, nint window, int objectId, int childId,
        uint threadId, uint eventTime)
    {
        var foregroundVersion = Interlocked.Increment(ref _foregroundVersion);
        Volatile.Write(ref _validatedTarget, null);
        lock (_gate)
        {
            if (_target is { } target && !IsCurrentTarget(target))
                HideCore();
        }
        ForegroundChanged?.Invoke(foregroundVersion);
    }

    private static bool IsUsableWindow(nint window)
    {
        return window != 0 && NativeMethods.IsWindow(window) != 0 && NativeMethods.IsWindowVisible(window) != 0 &&
               NativeMethods.IsIconic(window) == 0 &&
               NativeMethods.DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked == 0;
    }

    private bool IsCurrentTarget(GameOverlayTarget target)
    {
        return target.ForegroundVersion == Volatile.Read(ref _foregroundVersion) &&
               NativeMethods.GetForegroundWindow() == target.WindowHandle && IsUsableWindow(target.WindowHandle) &&
               NativeMethods.GetWindowThreadProcessId(target.WindowHandle, out var pid) == target.ThreadId &&
               pid == target.ProcessId &&
               HasCurrentGeometry(target);
    }

    private static bool HasCurrentGeometry(GameOverlayTarget target)
    {
        var previousDpi = NativeMethods.SetThreadDpiAwarenessContext(-4);
        if (previousDpi == 0) return false;
        try
        {
            if (NativeMethods.GetClientRect(target.WindowHandle, out var rect) == 0) return false;
            var topLeft = new NativePoint { X = rect.Left, Y = rect.Top };
            var bottomRight = new NativePoint { X = rect.Right, Y = rect.Bottom };
            if (NativeMethods.ClientToScreen(target.WindowHandle, ref topLeft) == 0 ||
                NativeMethods.ClientToScreen(target.WindowHandle, ref bottomRight) == 0) return false;
            var area = target.ClientBounds;
            if (topLeft.X != area.Left || topLeft.Y != area.Top ||
                (long)bottomRight.X - topLeft.X != area.Width || (long)bottomRight.Y - topLeft.Y != area.Height)
                return false;
            var monitor = NativeMethods.MonitorFromWindow(target.WindowHandle, 0);
            return monitor != 0 && NativeMethods.GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 &&
                   Math.Abs(dpiX / 96d - target.Scale) < 0.0001;
        }
        finally
        {
            _ = NativeMethods.SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private bool IsOverlayAt(GameOverlayBounds bounds)
    {
        return NativeMethods.GetWindowRect(_overlay, out var rect) != 0 && rect.Left == bounds.Left &&
               rect.Top == bounds.Top &&
               (long)rect.Right - rect.Left == bounds.Width && (long)rect.Bottom - rect.Top == bounds.Height;
    }

    private void HideCore()
    {
        _target = null;
        _presentedBounds = null;
        if (_overlay == 0) return;
        // Asynchronous hiding never waits for the UI thread and is safe from the
        // native guard while the UI is busy or shutting down.
        _ = NativeMethods.ShowWindowAsync(_overlay, 0);
        _ = NativeMethods.SetWindowPos(_overlay, -2, 0, 0, 0, 0,
            NoSize | NoMove | NoActivate | HideWindow | AsyncWindowPosition);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public NativePoint Point;
        public uint Private;
    }

    /// <summary>Declares the limited window and process metadata APIs required by the overlay adapter.</summary>
    private static partial class NativeMethods
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate void WinEventProcedure(nint hook, uint eventId, nint window, int objectId, int childId,
            uint threadId, uint eventTime);

        [LibraryImport("user32.dll")]
        internal static partial nint GetForegroundWindow();

        [LibraryImport("user32.dll")]
        internal static partial int IsWindow(nint window);

        [LibraryImport("user32.dll")]
        internal static partial int IsWindowVisible(nint window);

        [LibraryImport("user32.dll")]
        internal static partial int IsIconic(nint window);

        [LibraryImport("user32.dll")]
        internal static partial uint GetWindowThreadProcessId(nint window, out uint processId);

        [LibraryImport("user32.dll")]
        internal static partial int GetClientRect(nint window, out NativeRect rect);

        [LibraryImport("user32.dll")]
        internal static partial int GetWindowRect(nint window, out NativeRect rect);

        [LibraryImport("user32.dll")]
        internal static partial int ClientToScreen(nint window, ref NativePoint point);

        [LibraryImport("user32.dll")]
        internal static partial nint MonitorFromWindow(nint window, uint flags);

        [LibraryImport("shcore.dll")]
        internal static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

        [LibraryImport("user32.dll")]
        internal static partial nint SetThreadDpiAwarenessContext(nint context);

        [LibraryImport("dwmapi.dll")]
        internal static partial int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

        [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        internal static partial nint GetWindowLongPtr(nint window, int index);

        [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        internal static partial nint SetWindowLongPtr(nint window, int index, nint value);

        [LibraryImport("user32.dll")]
        internal static partial int SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height,
            uint flags);

        [LibraryImport("user32.dll")]
        internal static partial int ShowWindowAsync(nint window, int command);

        [LibraryImport("user32.dll")]
        internal static partial int SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

        [LibraryImport("user32.dll")]
        internal static partial nint SetWinEventHook(uint eventMin, uint eventMax, nint module,
            nint procedure, uint processId, uint threadId, uint flags);

        [LibraryImport("user32.dll")]
        internal static partial int UnhookWinEvent(nint hook);

        [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
        internal static partial int PeekMessage(out NativeMessage message, nint window, uint min, uint max, uint flags);

        [LibraryImport("user32.dll")]
        internal static partial int TranslateMessage(in NativeMessage message);

        [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
        internal static partial nint DispatchMessage(in NativeMessage message);
    }
}
