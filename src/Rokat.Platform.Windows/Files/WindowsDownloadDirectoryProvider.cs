using System.Runtime.InteropServices;
using Rokat.Client.Core.Files;
using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace Rokat.Platform.Windows.Files;

/// <summary>Uses the Windows known folder API so downloads follow the user's configured or redirected Downloads directory.</summary>
public sealed class WindowsDownloadDirectoryProvider : IDownloadDirectoryProvider
{
    public string GetDownloadsDirectory() => GetPath(KNOWN_FOLDER_FLAG.KF_FLAG_DEFAULT);

    /// <summary>Reads the shell's configured path without waiting for a redirected location to respond.</summary>
    public static string GetDownloadsShortcut() => GetPath(KNOWN_FOLDER_FLAG.KF_FLAG_DONT_VERIFY);

    private static string GetPath(KNOWN_FOLDER_FLAG flags)
    {
        var result = PInvoke.SHGetKnownFolderPath(PInvoke.FOLDERID_Downloads, flags,
            null, out var path);
        using (path)
        {
            result.ThrowOnFailure();
            return Marshal.PtrToStringUni(path.DangerousGetHandle())
                   ?? throw new IOException("The system Downloads directory is unavailable.");
        }
    }
}
