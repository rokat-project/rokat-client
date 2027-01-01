using System.Runtime.InteropServices;

namespace Rokat.Platform.Windows.Diagnostics;

/// <summary>Reads installed physical memory without enumerating devices.</summary>
public static partial class WindowsInstallationMemory
{
    public static ulong? ReadTotalBytes()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return GetPhysicallyInstalledSystemMemory(out var kilobytes) && kilobytes is > 0 and <= ulong.MaxValue / 1024
                ? kilobytes * 1024 : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPhysicallyInstalledSystemMemory(out ulong totalKilobytes);
}
