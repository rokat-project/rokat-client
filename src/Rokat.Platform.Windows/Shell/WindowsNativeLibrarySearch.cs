using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rokat.Platform.Windows.Shell;

/// <summary>Registers a private library directory with the Windows loader for the lifetime of the process.</summary>
public static partial class WindowsNativeLibrarySearch
{
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    public static void AddDirectory(string path)
    {
        if (AddDllDirectory(path) == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not register the native library directory '{path}'.");
        if (!SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not configure the native library search paths.");
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr AddDllDirectory(string newDirectory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);
}
