using System.Globalization;
using System.Text;

namespace Rokat.Client.Core.Files;

/// <summary>Streams a download into its system directory and atomically publishes it under a safe, unused file name.</summary>
public sealed class DownloadFileSaver(IDownloadDirectoryProvider directoryProvider)
{
    private readonly IDownloadDirectoryProvider _directoryProvider =
        directoryProvider ?? throw new ArgumentNullException(nameof(directoryProvider));

    private const int MaximumNameBytes = 200;
    private const int MaximumCollisionNameBytes = 255;

    public async Task<string> SaveAsync(string? fileName, Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeAsync);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = _directoryProvider.GetDownloadsDirectory();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new IOException("The system Downloads directory is unavailable.");
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var safeName = SafeFileName(fileName);
        var temporaryPath = Path.Combine(directory, ".rokat-download-" + Guid.NewGuid().ToString("N") + ".part");
        var ownsTemporaryFile = false;
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65_536,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporaryFile = true;
                await writeAsync(stream, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var destinationPath = MoveToAvailableName(temporaryPath, directory, safeName, cancellationToken);
            ownsTemporaryFile = false;
            return destinationPath;
        }
        finally
        {
            if (ownsTemporaryFile) File.Delete(temporaryPath);
        }
    }

    /// <summary>Atomically publishes a completed temporary file without replacing any existing path.</summary>
    internal static string MoveToAvailableName(string temporaryPath, string directory, string fileName,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(fileName);
        var stem = fileName[..^extension.Length];
        for (var number = 0L; ; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = number == 0
                ? fileName
                : CollisionName(stem, extension, number);
            var destinationPath = Path.Combine(directory, candidate);
            try
            {
                File.Move(temporaryPath, destinationPath, false);
                return destinationPath;
            }
            catch (IOException) when (File.Exists(destinationPath) || Directory.Exists(destinationPath))
            {
                // Another save can win the same name between checking it and moving this file.
            }
        }
    }

    private static string CollisionName(string stem, string extension, long number)
    {
        var suffix = " (" + number.ToString(CultureInfo.InvariantCulture) + ")";
        var maximumExtensionBytes = MaximumCollisionNameBytes - Encoding.UTF8.GetByteCount(suffix);
        var safeExtension = TruncateUtf8(extension, maximumExtensionBytes);
        var maximumStemBytes = MaximumCollisionNameBytes - Encoding.UTF8.GetByteCount(suffix) -
                               Encoding.UTF8.GetByteCount(safeExtension);
        return TruncateUtf8(stem, maximumStemBytes).TrimEnd('.', ' ') + suffix + safeExtension;
    }

    private static string SafeFileName(string? suppliedName)
    {
        var leaf = (suppliedName ?? "").Split('/', '\\').Last();
        var safe = new string(leaf.Select(character =>
                char.IsControl(character) || "<>:\"/\\|?*".Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(safe)) safe = "download";
        if (WindowsFileName.IsReserved(safe)) safe = "_" + safe;
        var extension = TruncateUtf8(Path.GetExtension(safe), 64);
        var originalExtension = Path.GetExtension(safe);
        var stem = TruncateUtf8(safe[..^originalExtension.Length],
            MaximumNameBytes - Encoding.UTF8.GetByteCount(extension)).TrimEnd('.', ' ');
        return (stem.Length == 0 ? "download" : stem) + extension;
    }

    private static string TruncateUtf8(string value, int maximumBytes)
    {
        var builder = new StringBuilder();
        Span<char> utf16 = stackalloc char[2];
        var bytes = 0;
        foreach (var rune in value.AsSpan().EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maximumBytes) break;
            builder.Append(utf16[..rune.EncodeToUtf16(utf16)]);
            bytes += rune.Utf8SequenceLength;
        }

        return builder.ToString();
    }
}
