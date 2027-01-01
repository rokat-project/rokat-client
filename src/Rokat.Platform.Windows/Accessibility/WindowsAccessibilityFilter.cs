using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rokat.Platform.Windows.Accessibility;

/// <summary>Blocks accessibility provider requests before UI-thread windows can expose managed UI Automation trees.</summary>
public sealed partial class WindowsAccessibilityFilter : IDisposable
{
    private const int WhCbt = 5;
    private const int HcbtCreateWindow = 3;
    private const uint WmGetObject = 0x003D;
    private const uint WmNcDestroy = 0x0082;
    private const int UiaRootObjectId = -25;
    private const int ClientObjectId = -4;
    private const nuint SubclassId = 0x524F4B41;
    private static readonly HookCallback CreationCallback = OnWindowCreating;
    private static readonly SubclassCallback WindowCallback = FilterAccessibility;
    private static readonly nint CreationProc = Marshal.GetFunctionPointerForDelegate(CreationCallback);
    private static readonly nint WindowProc = Marshal.GetFunctionPointerForDelegate(WindowCallback);
    private nint _hook;

    public WindowsAccessibilityFilter()
    {
        // Install before Avalonia creates an HWND: styling or Opened is too late,
        // since COM can request a provider while the native window is being initialized.
        _hook = SetWindowsHookEx(WhCbt, CreationProc, 0, GetCurrentThreadId());
        if (_hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        var hook = Interlocked.Exchange(ref _hook, 0);
        if (hook != 0) _ = UnhookWindowsHookEx(hook);
    }

    private static nint OnWindowCreating(int code, nint wParam, nint lParam)
    {
        // A thread-local CBT hook runs before WM_CREATE and before Avalonia assigns the input root.
        // Cancel creation if the filter cannot be installed; never throw through a native callback.
        if (code == HcbtCreateWindow && !SetWindowSubclass(wParam, WindowProc, SubclassId, 0)) return 1;
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private static nint FilterAccessibility(nint window, uint message, nint wParam, nint lParam,
        nuint subclassId, nuint referenceData)
    {
        // Object IDs are 32-bit values, with either sign extension possible on x64.
        switch (message)
        {
            case WmGetObject when unchecked((int)lParam) is UiaRootObjectId or ClientObjectId:
                return 0;
            case WmNcDestroy:
                _ = RemoveWindowSubclass(window, WindowProc, subclassId);
                break;
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    // Static delegates stay alive for native callbacks without retaining windows or their controls.
    // Each subclass removes itself on destruction; Windows releases the thread hook on process exit too.
    private delegate nint HookCallback(int code, nint wParam, nint lParam);

    private delegate nint SubclassCallback(nint window, uint message, nint wParam, nint lParam,
        nuint subclassId, nuint referenceData);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static partial nint SetWindowsHookEx(int hook, nint callback, nint module, uint threadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, nint callback, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, nint callback, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
