using System.Text;
using System.Text.RegularExpressions;
using Rokat.Contracts.Updates;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Application.Updates;

/// <summary>Reserves one download per profile and recovers its two temporary files after a process interruption.</summary>
internal sealed partial class UpdateDownloads
{
    private readonly string _root;
    private readonly string _journal;

    public UpdateDownloads(string root)
    {
        _root = root;
        _journal = Path.Combine(root, "download.lock");
        if (!File.Exists(_journal)) return;
        try
        {
            using var journal = Open(FileMode.Open);
            Recover(journal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A live instance can still be downloading or waiting for the helper to finish.
            ClientFailureDiagnostics.Record(error, "ResumeUpdateDownloadCleanup");
        }
    }

    public async Task RunAsync(string archiveName, Func<string, Task> downloadAndStage)
    {
        if (!ArchiveName().IsMatch(archiveName)) throw new InvalidDataException("Invalid client package name.");
        Directory.CreateDirectory(_root);
        await using var journal = Open(FileMode.OpenOrCreate);
        Recover(journal);
        var id = Guid.NewGuid().ToString("N");
        var directory = DirectoryPath(id);
        if (Directory.Exists(directory)) throw new IOException("Download directory already exists.");
        journal.Write(Encoding.ASCII.GetBytes(id + archiveName));
        journal.Flush(flushToDisk: true);
        try
        {
            Directory.CreateDirectory(directory);
            RejectLink(directory);
            await downloadAndStage(directory).ConfigureAwait(false);
        }
        finally
        {
            try { Recover(journal); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ClientFailureDiagnostics.Record(error, "CleanUpdateDownload");
            }
        }
    }

    private FileStream Open(FileMode mode)
    {
        RejectLink(_root);
        RejectLink(_journal);
        return new FileStream(_journal, mode, FileAccess.ReadWrite, FileShare.None);
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("An update download path is a link.");
    }

    private string DirectoryPath(string id) => Path.Combine(_root, "download-" + id);

    private void Recover(FileStream journal)
    {
        switch (journal.Length)
        {
            case 0:
                return;
            case > 32 and <= 128:
                {
                    journal.Position = 0;
                    Span<byte> bytes = stackalloc byte[(int)journal.Length];
                    journal.ReadExactly(bytes);
                    var id = Encoding.ASCII.GetString(bytes[..32]);
                    var archive = Encoding.ASCII.GetString(bytes[32..]);
                    if (Guid.TryParseExact(id, "N", out _) && ArchiveName().IsMatch(archive))
                    {
                        var directory = DirectoryPath(id);
                        RejectLink(directory);
                        if (Directory.Exists(directory))
                        {
                            File.Delete(Path.Combine(directory, archive));
                            File.Delete(Path.Combine(directory, ReleaseManifestVerifier.ManifestName));
                            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                        }
                    }
                    break;
                }
        }
        journal.SetLength(0);
        journal.Position = 0;
        journal.Flush(flushToDisk: true);
    }

    [GeneratedRegex(@"\ARokat-[0-9]{1,10}\.[0-9]{1,10}\.[0-9]{1,10}-[0-9a-f]{7}-win-x64-native-aot\.zip\z")]
    private static partial Regex ArchiveName();
}
