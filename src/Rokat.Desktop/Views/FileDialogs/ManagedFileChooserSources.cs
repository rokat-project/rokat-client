using Lucide.Avalonia;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Provides filesystem entries and shortcuts for the managed file chooser.</summary>
internal static class ManagedFileChooserSources
{
    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
    };

    /// <summary>Preserves explicit locations and starts in a local folder by default on Windows.</summary>
    internal static string GetInitialDirectory(string? suggested)
    {
        if (!string.IsNullOrWhiteSpace(suggested) && Path.IsPathFullyQualified(suggested))
        {
            try { return Path.GetFullPath(suggested); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!OperatingSystem.IsWindows()) return string.IsNullOrWhiteSpace(home) ? "/" : home;
        if (Path.GetPathRoot(home) is [_, ':', _] root && new DriveInfo(root).DriveType == DriveType.Fixed
            && Directory.Exists(home)) return home;
        return Path.GetPathRoot(Environment.SystemDirectory)!;
    }

    /// <summary>Enumerates one directory lazily. Filesystem errors are reported to the caller.</summary>
    internal static IEnumerable<ManagedFileChooserItemViewModel> GetChildren(string directory, bool foldersOnly, CancellationToken token)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Enumeration))
        {
            token.ThrowIfCancellationRequested();
            // Entries may disappear or become inaccessible after enumeration.
            ManagedFileChooserItemViewModel item;
            try
            {
                var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                if (foldersOnly && !isDirectory)
                    continue;

                item = new(entry.FullName, entry.Name, isDirectory,
                    isDirectory ? 0 : ((FileInfo)entry).Length, entry.LastWriteTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return item;
        }
    }

    /// <summary>Enumerates standard user folders and filesystem roots without probing drive readiness.</summary>
    internal static IEnumerable<ManagedFileChooserItemViewModel> GetQuickLinks(CancellationToken token)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        (string Path, string Key, LucideIconKind Icon)[] folders =
        [
            (Folder(Environment.SpecialFolder.DesktopDirectory), "FileDialogDesktop", LucideIconKind.Monitor),
            (home, "FileDialogHome", LucideIconKind.House),
            (Folder(Environment.SpecialFolder.MyDocuments), "FileDialogDocuments", LucideIconKind.FileText),
            (GetDownloads(home), "FileDialogDownloads", LucideIconKind.Download),
            (Folder(Environment.SpecialFolder.MyPictures), "FileDialogPictures", LucideIconKind.Image),
            (Folder(Environment.SpecialFolder.MyMusic), "DiscoveryCategory_music", LucideIconKind.AudioLines),
            (Folder(Environment.SpecialFolder.MyVideos), "FileDialogVideos", LucideIconKind.Video)
        ];
        foreach (var (path, key, icon) in folders)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(Path.TrimEndingDirectorySeparator(path)))
                yield return new(path, Strings.Get(key), true, 0, default, icon);
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            token.ThrowIfCancellationRequested();
            var path = drive.Name;
            if (OperatingSystem.IsLinux() && (path is "/proc" or "/sys" or "/dev" ||
                path.StartsWith("/proc/", StringComparison.Ordinal) || path.StartsWith("/sys/", StringComparison.Ordinal) ||
                path.StartsWith("/dev/", StringComparison.Ordinal))) continue;
            if (OperatingSystem.IsMacOS() && path != "/" && !path.StartsWith("/Volumes/", StringComparison.Ordinal)) continue;
            if (seen.Add(Path.TrimEndingDirectorySeparator(path)))
                yield return new(path, path, true, 0, default, LucideIconKind.HardDrive);
        }

        static string Folder(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
    }

    private static string GetDownloads(string home)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try { return Platform.Windows.Files.WindowsDownloadDirectoryProvider.GetDownloadsShortcut(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
        }
#endif
        return string.IsNullOrWhiteSpace(home) ? string.Empty : Path.Combine(home, "Downloads");
    }
}
