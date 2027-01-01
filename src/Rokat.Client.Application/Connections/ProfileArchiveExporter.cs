using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Core;
using Rokat.Client.Core.Connections;
using Rokat.Client.Application.DirectMessages;

namespace Rokat.Client.Application.Connections;

/// <summary>Creates the portable profile archive shared by Desktop and the console client.</summary>
public static class ProfileArchiveExporter
{
    /// <summary>Writes a complete archive atomically, excluding runtime files selected by the caller.</summary>
    public static Task ExportAsync(string destination, string root, PasswordCredentialStore store,
        IProfileFileAccess profileFiles, Func<string, bool> isManaged, Func<string, bool> excludeEntry,
        CancellationToken cancellationToken, bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(profileFiles);
        ArgumentNullException.ThrowIfNull(isManaged);
        ArgumentNullException.ThrowIfNull(excludeEntry);
        return Task.Run(async () =>
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            destination = Path.GetFullPath(destination);
            if (destination.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose an archive destination outside the profile directory.");

            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[]? vault = null;
            byte[]? profileKey = null;
            try
            {
                (vault, profileKey) =
                    await store.CaptureForTransferAsync(cancellationToken).ConfigureAwait(false);
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    await using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
                    {
                        await WriteEntryAsync(archive, ProfileTransferFormat.Header, ProfileTransferFormat.Magic.ToArray(),
                            cancellationToken).ConfigureAwait(false);
                        await WriteEntryAsync(archive, ProfileTransferFormat.Vault, vault, cancellationToken)
                            .ConfigureAwait(false);
                        var counter = new ExportByteCounter();
                        counter.AddEntry();
                        counter.AddEntry();
                        counter.Add(ProfileTransferFormat.Magic.Length);
                        counter.Add(vault.Length);

                        if (profileKey is null)
                        {
                            await AddDirectoryAsync(root, string.Empty, archive, counter, profileFiles,
                                isManaged, excludeEntry, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await using var profile = await archive
                                .CreateEntry(ProfileTransferFormat.Profile, CompressionLevel.NoCompression)
                                .OpenAsync(cancellationToken).ConfigureAwait(false);
                            await using var encrypted = ProfileTransferEncryption.CreateEncryptingStream(profile, profileKey,
                                SHA256.HashData(vault));
                            await using var snapshot = new ZipArchive(encrypted, ZipArchiveMode.Create, true);
                            await AddDirectoryAsync(root, string.Empty, snapshot, counter, profileFiles,
                                isManaged, excludeEntry, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    output.Flush(true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite);
            }
            finally
            {
                if (profileKey is not null) CryptographicOperations.ZeroMemory(profileKey);
                if (vault is not null) CryptographicOperations.ZeroMemory(vault);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }, cancellationToken);
    }

    private static async Task WriteEntryAsync(ZipArchive archive, string name, ReadOnlyMemory<byte> bytes,
        CancellationToken token)
    {
        await using var entry = await archive.CreateEntry(name, CompressionLevel.NoCompression)
            .OpenAsync(token).ConfigureAwait(false);
        await entry.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    private static async Task AddDirectoryAsync(string directory, string relative, ZipArchive archive,
        ExportByteCounter counter, IProfileFileAccess profileFiles, Func<string, bool> isManaged,
        Func<string, bool> excludeEntry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Profile directories must not be symbolic links.");
        if (relative.Length > 0)
        {
            counter.AddEntry();
            archive.CreateEntry(relative + "/");
        }

        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (relative.Length == 0 && (name.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals("voice-drafts", StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals(PasswordCredentialStore.DeviceUnlockFileName,
                                             StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals(ProfileTransferFormat.Profile,
                                             StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals(ProfileTransferFormat.Header,
                                             StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals(ProfileTransferFormat.Vault, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (relative.Equals(DirectMessageLocalStore.Folder, StringComparison.OrdinalIgnoreCase) &&
                name.Equals(DirectMessageLocalStore.ChangesFolder, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            var entryName = relative.Length == 0 ? name : relative + "/" + name;
            if (excludeEntry(entryName)) continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Profile files must not be symbolic links.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (!ProfileTransferFormat.IsPortableDirectory(entryName, isManaged)) continue;
                await AddDirectoryAsync(path, entryName, archive, counter, profileFiles, isManaged,
                    excludeEntry, token).ConfigureAwait(false);
                continue;
            }

            if (!ProfileTransferFormat.IsPortableFile(entryName, isManaged)) continue;

            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            counter.AddEntry();
            await using var target = await entry.OpenAsync(token).ConfigureAwait(false);
            var serialized = await ReadProfileFileAsync(path, entryName, profileFiles, token).ConfigureAwait(false);
            try
            {
                counter.Add(serialized.Length);
                await target.WriteAsync(serialized, token).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(serialized);
            }
        }
    }

    private static async Task<byte[]> ReadProfileFileAsync(string path, string relativePath,
        IProfileFileAccess profileFiles, CancellationToken token)
    {
        if (!relativePath.StartsWith(DirectMessageLocalStore.Folder + "/", StringComparison.OrdinalIgnoreCase) ||
            !relativePath.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            return profileFiles.Read(path);

        var inbox = await DirectMessageLocalStore.ReadAsync(path, profileFiles, token).ConfigureAwait(false);
        var portableInbox = DirectMessageLocalStore.PrepareForArchive(inbox);
        return JsonSerializer.SerializeToUtf8Bytes(portableInbox, DirectMessageJsonContext.Default.DirectInboxFile);
    }

    /// <summary>Keeps archive output within the existing entry and expansion limits.</summary>
    private sealed class ExportByteCounter
    {
        private long _total;
        private int _entries;

        public void AddEntry()
        {
            if (++_entries > ProfileTransferFormat.MaximumEntries)
                throw new InvalidDataException("Profile archive contains too many files.");
        }

        public void Add(long length)
        {
            if (length > ProfileTransferEncryption.MaximumPayloadBytes - _total)
                throw new InvalidDataException("Profile archive exceeds the supported import size.");
            _total += length;
        }
    }
}
