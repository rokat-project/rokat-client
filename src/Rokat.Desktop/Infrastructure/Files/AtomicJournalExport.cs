namespace Rokat.Desktop.Infrastructure.Files;

/// <summary>Replaces the chosen local file only after a complete successful journal export, preserving it on cancellation or failure.</summary>
public static class AtomicJournalExport
{
    public static async Task<bool> SaveAsync(string path, Func<Stream, CancellationToken, Task<bool>> write,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(write);
        var destination = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(destination) ??
                        throw new ArgumentException("A local destination is required.", nameof(path));
        var temporary = Path.Combine(directory,
            "." + Path.GetFileName(destination) + ".rokat-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (!await write(stream, cancellationToken)) return false;
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
            return true;
        }
        finally
        {
            try
            {
                File.Delete(temporary);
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
