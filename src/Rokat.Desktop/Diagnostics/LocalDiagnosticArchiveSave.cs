namespace Rokat.Desktop.Diagnostics;

/// <summary>Saves a diagnostic ZIP to a local file and replaces an existing archive only after completion.</summary>
public static class LocalDiagnosticArchiveSave
{
    public static async Task<bool> SaveAsync(string targetPath, Func<Stream, CancellationToken, Task<bool>> writeArchive,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(writeArchive);
        cancellationToken.ThrowIfCancellationRequested();

        var fullTargetPath = Path.GetFullPath(targetPath);
        if (fullTargetPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetPathRoot(fullTargetPath) is { Length: > 0 } root &&
            new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException("A local archive destination is required.");
        var parentDirectory = Path.GetDirectoryName(fullTargetPath)
            ?? throw new IOException("The archive destination is invalid.");
        var stagingPath = Path.Combine(parentDirectory, $".rokat-diagnostics-{Guid.NewGuid():N}.tmp");
        try
        {
            bool partial;
            await using (var stagingFile = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite,
                             FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                partial = await writeArchive(stagingFile, cancellationToken).ConfigureAwait(false);
                await stagingFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                stagingFile.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagingPath, fullTargetPath, overwrite);
            return partial;
        }
        finally
        {
            try
            {
                if (File.Exists(stagingPath)) File.Delete(stagingPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
