using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rokat.Platform.Windows.Notifications;

/// <summary>Applies an overlay to a Windows taskbar button from its owning UI thread.</summary>
public static unsafe partial class WindowsTaskbarOverlay
{
    private static readonly Guid TaskbarListClass = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid TaskbarList3Interface = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");
    private const uint InProcessServer = 1;
    private const uint IconResourceVersion = 0x00030000;

    // ITaskbarList3 ABI slots from ShObjIdl_core.h, including inherited methods.
    private const int ReleaseSlot = 2;
    private const int InitializeSlot = 3;
    private const int SetOverlayIconSlot = 18;

    public static uint RegisterButtonCreatedMessage() => RegisterWindowMessageW("TaskbarButtonCreated");

    public static bool TrySet(nint window, ReadOnlySpan<byte> png, string? description)
    {
        if (CoCreateInstance(in TaskbarListClass, 0, InProcessServer, in TaskbarList3Interface, out var taskbar) < 0)
            return false;

        var methods = *(nint**)taskbar;
        nint icon = 0;
        try
        {
            var initialize = (delegate* unmanaged[Stdcall]<nint, int>)methods[InitializeSlot];
            if (initialize(taskbar) < 0) return false;
            if (!png.IsEmpty)
            {
                fixed (byte* pixels = png)
                    icon = CreateIconFromResourceEx(pixels, (uint)png.Length, 1, IconResourceVersion, 0, 0, 0);
                if (icon == 0) return false;
            }

            var setOverlay =
                (delegate* unmanaged[Stdcall]<nint, nint, nint, char*, int>)methods[SetOverlayIconSlot];
            fixed (char* text = description)
                return setOverlay(taskbar, window, icon, text) >= 0;
        }
        finally
        {
            var iconCleanupError = icon != 0 && DestroyIcon(icon) == 0 ? Marshal.GetLastPInvokeError() : (int?)null;
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)methods[ReleaseSlot];
            release(taskbar);
            if (iconCleanupError is { } error)
                Trace.TraceWarning("DestroyIcon failed for the taskbar overlay icon ({0}).", error);
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId,
        out nint instance);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconFromResourceEx(byte* data, uint size, int isIcon, uint version,
        int width, int height, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int DestroyIcon(nint icon);
}
