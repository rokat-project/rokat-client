namespace Rokat.Client.Core.Connections;

/// <summary>Defines which local profile files are protected by the profile's local data key.</summary>
public static class ProfileFileCatalog
{
    private static readonly HashSet<string> RootFiles =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "profile.json", "language.txt", "onboarding.json", "notifications.json", "stream.json", "game-overlay.json",
        "emoji-recent.json", "shell.json", "participant-volumes.json", "audio.json", "text-navigation.json"
    ];

    private static readonly HashSet<string> ProfileDirectories =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "DirectMessages", "read-state"
    ];

    /// <summary>Returns whether a profile-relative path is protected and included as managed profile data.</summary>
    public static bool IsManaged(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var name = relativePath.Replace('\\', '/');
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
        var separator = name.IndexOf('/');
        if (separator >= 0) return ProfileDirectories.Contains(name[..separator]);
        return RootFiles.Contains(name) || name.StartsWith("file-transfers-", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns whether a first-level profile directory contains protected profile data.</summary>
    private static bool IsProfileDirectory(string name) => ProfileDirectories.Contains(name);

    /// <summary>Enumerates protected profile files while rejecting links and invalid storage paths.</summary>
    public static IEnumerable<string> EnumerateManagedFiles(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(path);
            if (IsProfileDirectory(name))
            {
                foreach (var file in EnumerateManagedDirectory(path))
                    if (IsManaged(Path.GetRelativePath(root, file)))
                        yield return file;
            }
            else if (IsManaged(name))
            {
                if ((GetStorageAttributes(path) & FileAttributes.Directory) != 0)
                    throw new IOException("A profile file path refers to a directory.");
                yield return path;
            }
        }
    }

    private static IEnumerable<string> EnumerateManagedDirectory(string directory)
    {
        if ((GetStorageAttributes(directory) & FileAttributes.Directory) == 0)
            throw new IOException("A profile storage directory refers to a file.");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((GetStorageAttributes(path) & FileAttributes.Directory) == 0) yield return path;
            else
                foreach (var file in EnumerateManagedDirectory(path))
                    yield return file;
        }
    }

    private static FileAttributes GetStorageAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        return (attributes & FileAttributes.ReparsePoint) != 0
            ? throw new IOException("Profile storage paths must not contain links.")
            : attributes;
    }
}
