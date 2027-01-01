using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Core.Connections;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Serilog;
using Serilog.Events;

namespace Rokat.Client.Application.Connections;

/// <summary>Stages a bounded profile archive, authenticates its vault and restores files with rollback before first use.</summary>
public static class ProfileArchiveImporter
{
    private const string JournalPath = DirectMessageLocalStore.Folder + "/" + DirectMessageLocalStore.ChangesFolder;

    public static Task<bool> ImportAsync(string source, string root,
        Func<string, bool> isManaged, Func<string, IEnumerable<string>> enumerateManagedFiles,
        string? profilePassword, ProfileDeviceUnlock? deviceUnlock,
        Func<PasswordCredentialStore, CancellationToken, Task> unlockRestored, bool requireEmptyDestination,
        CancellationToken token, Action? beforePublish = null)
    {
        ArgumentNullException.ThrowIfNull(unlockRestored);
        return ImportCoreAsync(source, root, isManaged, enumerateManagedFiles, profilePassword, deviceUnlock,
            (staged, _, cancellation) => unlockRestored(staged, cancellation), requireEmptyDestination, false,
            beforePublish, token);
    }

    /// <summary>Replaces the existing profile after archive verification and explicit confirmation by the caller.</summary>
    public static Task<bool> ReplaceAsync(string source, string root,
        Func<string, bool> isManaged, Func<string, IEnumerable<string>> enumerateManagedFiles,
        string? profilePassword, ProfileDeviceUnlock? deviceUnlock, PasswordCredentialStore destination,
        CancellationToken token, Action? beforePublish = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return ImportCoreAsync(source, root, isManaged, enumerateManagedFiles, profilePassword, deviceUnlock,
            destination.UnlockRestoredAsync, requireEmptyDestination: false, replaceExistingProfile: true,
            beforePublish, token);
    }

    private static Task<bool> ImportCoreAsync(string source, string root,
        Func<string, bool> isManaged, Func<string, IEnumerable<string>> enumerateManagedFiles,
        string? profilePassword, ProfileDeviceUnlock? deviceUnlock,
        Func<PasswordCredentialStore, Action?, CancellationToken, Task> unlockRestored, bool requireEmptyDestination,
        bool replaceExistingProfile, Action? beforePublish, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(isManaged);
        ArgumentNullException.ThrowIfNull(enumerateManagedFiles);
        return Task.Run(async () =>
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!replaceExistingProfile && File.Exists(Path.Combine(root, ProfileTransferFormat.Vault)))
                throw new InvalidOperationException("A profile already exists.");
            for (var directory = root; directory is not null; directory = Path.GetDirectoryName(directory))
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Profile paths must not contain links.");
            Directory.CreateDirectory(root);
            if (requireEmptyDestination && Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidOperationException("Choose an empty destination profile directory.");
            if (replaceExistingProfile) ProfileReplacementRecovery.Recover(root, isManaged);
            var temporaryRoot = Path.GetFullPath(Path.Combine(root, ".tmp"));
            if (Directory.Exists(temporaryRoot) &&
                (File.GetAttributes(temporaryRoot) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The staging directory must not be a link.");
            var staging = Path.GetFullPath(Path.Combine(temporaryRoot, "import-" + Guid.NewGuid().ToString("N")));
            if (!staging.StartsWith(temporaryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid staging path.");
            var extracted = Path.Combine(staging, "profile");
            var backup = Path.Combine(staging, "backup");
            Directory.CreateDirectory(extracted);
            var keepRecoveryFiles = false;
            var publishedFiles = new List<(string Target, string? Backup)>();
            try
            {
                await using var stagedVault =
                    new PasswordCredentialStore(Path.Combine(extracted, ProfileTransferFormat.Vault), deviceUnlock);
                if (!await StageProfileAsync(source, root, staging, extracted, isManaged, enumerateManagedFiles,
                            profilePassword, stagedVault, replaceExistingProfile, token)
                        .ConfigureAwait(false)) return false;
                await stagedVault.PrepareForRestoreAsync(token).ConfigureAwait(false);
                // Persist any local import marker before publishing even the first restored file.
                beforePublish?.Invoke();

                // Publish the vault last: an interrupted restore never advertises a ready profile.
                var files = Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories)
                    .Select(file => (File: file, Relative: Path.GetRelativePath(extracted, file)))
                    .Where(item => ShouldPublish(item.Relative, isManaged, replaceExistingProfile))
                    .OrderBy(item => item.Relative.Equals(ProfileTransferFormat.Vault, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (replaceExistingProfile)
                {
                    var deviceRecord = Path.Combine(root, PasswordCredentialStore.DeviceUnlockFileName);
                    var networkJournal = Path.GetFullPath(Path.Combine(root, ProfileTransferFormat.Vault + ".network"));
                    var existingFiles = enumerateManagedFiles(root).Append(deviceRecord).Append(networkJournal)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var targets = files
                        .Select(file => Path.GetFullPath(Path.Combine(root, file.Relative)))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var existingTargets = existingFiles
                        .Where(File.Exists)
                        .Where(existing =>
                        {
                            var relative = GetSafeRelativePath(root, existing);
                            return isManaged(relative) || existing.Equals(deviceRecord, StringComparison.OrdinalIgnoreCase) ||
                                   existing.Equals(networkJournal, StringComparison.OrdinalIgnoreCase);
                        })
                        .ToArray();
                    var entries = existingTargets.Select(path => new ProfileReplacementRecovery.Entry(
                            GetSafeRelativePath(root, path), true))
                        .ToDictionary(entry => entry.Target, StringComparer.OrdinalIgnoreCase);
                    foreach (var target in targets)
                    {
                        var relative = GetSafeRelativePath(root, target);
                        ValidateNoLinks(root, target);
                        entries.TryAdd(relative, new ProfileReplacementRecovery.Entry(relative, File.Exists(target)));
                    }

                    var journal = entries.Values.OrderBy(entry => entry.Target, StringComparer.OrdinalIgnoreCase).ToArray();
                    ProfileReplacementRecovery.Begin(root, staging, journal, isManaged, token);

                    for (var index = 0; index < journal.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = journal[index];
                        if (!entry.Existed) continue;
                        var existing = Path.Combine(root, entry.Target);
                        Directory.CreateDirectory(backup);
                        File.Move(existing, ProfileReplacementRecovery.BackupPath(staging, index));
                    }
                }

                foreach (var (file, relative) in files)
                {
                    token.ThrowIfCancellationRequested();
                    var target = Path.GetFullPath(Path.Combine(root, relative));
                    // Existing parent links must not redirect publication outside the profile.
                    for (var directory = Path.GetDirectoryName(target);
                         directory is not null;
                         directory = Path.GetDirectoryName(directory))
                    {
                        if (Directory.Exists(directory) &&
                            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Profile paths must not contain links.");
                        if (directory.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    switch (replaceExistingProfile)
                    {
                        case true when File.Exists(target):
                            throw new IOException("The destination profile changed during import.");
                        case false when File.Exists(target):
                            var saved = Path.Combine(backup, publishedFiles.Count.ToString());
                            Directory.CreateDirectory(backup);
                            File.Move(target, saved);
                            publishedFiles.Add((target, saved));
                            break;
                        case false:
                            publishedFiles.Add((target, null));
                            break;
                    }
                    File.Move(file, target);
                }

                await unlockRestored(stagedVault, replaceExistingProfile ? () => ProfileReplacementRecovery.Commit(staging) : null,
                    token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                try
                {
                    if (replaceExistingProfile)
                    {
                        if (ProfileReplacementRecovery.HasJournal(staging))
                            ProfileReplacementRecovery.Rollback(root, staging, isManaged);
                    }
                    else
                        foreach (var item in publishedFiles.AsEnumerable().Reverse())
                        {
                            File.Delete(item.Target);
                            if (item.Backup is not null) File.Move(item.Backup, item.Target);
                        }
                }
                catch (Exception rollbackException)
                {
                    keepRecoveryFiles = true;
                    Log.Logger.WriteSafeFailure(rollbackException, "OnboardingImportRollback",
                        LogEventLevel.Error, stage: "Rollback",
                        failureCode: "ProfileRollbackFailed.RecoveryFilesRetained");
                    throw;
                }

                throw;
            }
            finally
            {
                // Preserve backups if the filesystem prevented rollback; cleanup must not destroy recovery data.
                if (!keepRecoveryFiles && Directory.Exists(staging))
                    try
                    {
                        Directory.Delete(staging, true);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Log.Logger.WriteSafeFailure(error, "OnboardingImportCleanup", stage: "DeleteStaging",
                            failureCode: "StagingCleanupFailed");
                    }
            }
        }, token);
    }

    /// <summary>Restores the previous profile after an interrupted replacement, before the vault opens.</summary>
    public static void RecoverInterruptedReplacement(string root, Func<string, bool> isManaged) =>
        ProfileReplacementRecovery.Recover(root, isManaged);

    private static bool ShouldPublish(string relative, Func<string, bool> isManaged, bool replaceExistingProfile)
    {
        var segments = relative.Split(Path.DirectorySeparatorChar);
        if (segments.Any(part => part.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
                                 part.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) ||
            segments[0].Equals("voice-drafts", StringComparison.OrdinalIgnoreCase)) return false;
        return !replaceExistingProfile || isManaged(relative) ||
               relative.Equals(ProfileTransferFormat.Vault, StringComparison.OrdinalIgnoreCase) ||
               relative.Equals(PasswordCredentialStore.DeviceUnlockFileName, StringComparison.OrdinalIgnoreCase) ||
               relative.Equals(ProfileTransferFormat.Vault + ".network", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetSafeRelativePath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == "." ||
            relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is ".." or "."))
            throw new IOException("Invalid managed profile path.");
        return relative;
    }

    private static void ValidateNoLinks(string root, string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Profile paths must not contain links.");
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) return;
        }
        throw new IOException("Invalid managed profile path.");
    }


    private static async Task<bool> StageProfileAsync(string source, string root, string staging, string extracted,
        Func<string, bool> isManaged, Func<string, IEnumerable<string>> enumerateManagedFiles,
        string? profilePassword,
        PasswordCredentialStore vault, bool replaceExistingProfile, CancellationToken token)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (input.Length > ProfileTransferEncryption.MaximumEncryptedPayloadBytes +
            PasswordCredentialStore.MaximumFileSize + 16L * 1024 * 1024)
            throw new InvalidDataException("Profile archive is too large.");
        await using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > ProfileTransferFormat.MaximumEntries)
            throw new InvalidDataException("Too many archive entries.");
        var headers = archive.Entries.Where(entry =>
            entry.FullName.Equals(ProfileTransferFormat.Header, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (headers.Length != 1 || headers[0].FullName != ProfileTransferFormat.Header ||
            headers[0].Length != ProfileTransferFormat.Magic.Length)
            throw new InvalidDataException("Unsupported profile archive version.");
        await using (var header = await headers[0].OpenAsync(token).ConfigureAwait(false))
        {
            var magic = new byte[ProfileTransferFormat.Magic.Length];
            await header.ReadExactlyAsync(magic, token).ConfigureAwait(false);
            if (!magic.AsSpan().SequenceEqual(ProfileTransferFormat.Magic) || header.ReadByte() != -1)
                throw new InvalidDataException("Unsupported profile archive version.");
        }
        var vaultEntry = archive.GetEntry(ProfileTransferFormat.Vault);
        if (vaultEntry is null || vaultEntry.Length is <= 0 or > PasswordCredentialStore.MaximumFileSize)
            throw new InvalidDataException("Missing or invalid profile vault.");
        var profile = archive.GetEntry(ProfileTransferFormat.Profile);
        if (profile is not null && archive.Entries.Count != 3)
            throw new InvalidDataException("Invalid encrypted profile contents.");

        var envelope = new byte[(int)vaultEntry.Length];
        byte[]? profileKey = null;
        byte[]? localDataKey = null;
        try
        {
            await using (var vaultInput = await vaultEntry.OpenAsync(token).ConfigureAwait(false))
            await using (var contents = new ArchiveEntryStream(vaultInput, vaultEntry.Length))
            {
                await contents.ReadExactlyAsync(envelope, token).ConfigureAwait(false);
                if (contents.ReadByte() != -1) throw new InvalidDataException("Invalid profile vault length.");
            }

            var vaultPath = Path.Combine(extracted, ProfileTransferFormat.Vault);
            await File.WriteAllBytesAsync(vaultPath, envelope, token).ConfigureAwait(false);
            if (profilePassword is null)
            {
                if (!await vault.TryUnlockWithoutPasswordAsync(token).ConfigureAwait(false)) return false;
            }
            else
            {
                await vault.UnlockAsync(profilePassword, token).ConfigureAwait(false);
            }

            if (vault.IsLocalProtectionPending)
                throw new InvalidDataException("The archive contains an incomplete profile protection transition.");
            profileKey = await vault.GetTransferKeyAsync(token).ConfigureAwait(false);
            localDataKey = await vault.GetLocalDataKeyAsync(token).ConfigureAwait(false);

            if (profileKey is null)
            {
                if (profile is not null) throw new InvalidDataException("Unexpected encrypted profile snapshot.");
                await ExtractProfileAsync(archive, vaultEntry, extracted, vaultEntry.Length, null, isManaged, token)
                    .ConfigureAwait(false);
            }
            else
            {
                if (profile is null)
                    throw new InvalidDataException("Invalid encrypted profile contents.");
                await using var encrypted = await profile.OpenAsync(token).ConfigureAwait(false);
                await using var decrypted = await ProfileTransferEncryption.DecryptAsync(encrypted, profile.Length,
                        Path.Combine(staging, "snapshot.tmp"), profileKey, SHA256.HashData(envelope), token)
                    .ConfigureAwait(false);
                await using var snapshot = new ZipArchive(decrypted, ZipArchiveMode.Read, true);
                await ExtractProfileAsync(snapshot, null, extracted, vaultEntry.Length, localDataKey, isManaged, token)
                    .ConfigureAwait(false);
                if (!replaceExistingProfile)
                    await StageExistingPrivateFilesAsync(root, extracted, localDataKey!, enumerateManagedFiles, token)
                        .ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            if (profileKey is not null) CryptographicOperations.ZeroMemory(profileKey);
            if (localDataKey is not null) CryptographicOperations.ZeroMemory(localDataKey);
            CryptographicOperations.ZeroMemory(envelope);
        }
    }

    private static async Task ExtractProfileAsync(ZipArchive archive, ZipArchiveEntry? vaultEntry, string extracted,
        long total, byte[]? localDataKey, Func<string, bool> isManaged, CancellationToken token)
    {
        if (archive.Entries.Count > ProfileTransferFormat.MaximumEntries)
            throw new InvalidDataException("Too many archive entries.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(extracted, ProfileTransferFormat.Vault)
        };
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry == vaultEntry || vaultEntry is not null && entry.FullName == ProfileTransferFormat.Header) continue;
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(part =>
                    part is ".." or "." ||
                    part.EndsWith(' ') || part.EndsWith('.')) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Invalid archive path.");
            var path = Path.GetFullPath(Path.Combine(extracted, name));
            if (!path.StartsWith(extracted + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !paths.Add(Path.TrimEndingDirectorySeparator(path)))
                throw new InvalidDataException("Invalid or duplicate archive path.");
            var relativePath = Path.GetRelativePath(extracted, path).Replace('\\', '/');
            if (relativePath.Equals("onboarding.json", StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals(PasswordCredentialStore.DeviceUnlockFileName, StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals(ProfileTransferFormat.Vault + ".network", StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith(PasswordCredentialStore.DeviceUnlockFileName + "/",
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (relativePath.Equals(JournalPath, StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith(JournalPath + "/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A profile archive must contain a complete direct-message snapshot.");
            if (name.EndsWith('/'))
            {
                if (!ProfileTransferFormat.IsPortableDirectory(relativePath.TrimEnd('/'), isManaged) || entry.Length != 0)
                    throw new InvalidDataException("Invalid profile directory.");
                Directory.CreateDirectory(path);
                continue;
            }
            if (!ProfileTransferFormat.IsPortableFile(relativePath, isManaged))
                throw new InvalidDataException("This file is not part of a portable profile.");

            if (entry.Length > ProfileTransferEncryption.MaximumPayloadBytes - total)
                throw new InvalidDataException("Profile archive is too large.");
            total += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var input = await entry.OpenAsync(token).ConfigureAwait(false);
            if (IsDirectInboxEntry(name))
            {
                var bytes = await ResetDirectInboxAsync(input, entry.Length, path, token)
                    .ConfigureAwait(false);
                await WriteManagedEntryAsync(path, relativePath, bytes, localDataKey, token).ConfigureAwait(false);
            }
            else if (localDataKey is not null && isManaged(relativePath))
            {
                await using var bounded = new ArchiveEntryStream(input, entry.Length);
                var bytes = new byte[checked((int)entry.Length)];
                try
                {
                    await bounded.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    if (bounded.ReadByte() != -1) throw new InvalidDataException("Invalid archive entry length.");
                    await WriteManagedEntryAsync(path, relativePath, bytes, localDataKey, token).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
            else
            {
                await using var bounded = new ArchiveEntryStream(input, entry.Length);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous);
                await bounded.CopyToAsync(output, token).ConfigureAwait(false);
                if (bounded.Position != entry.Length) throw new InvalidDataException("Incomplete archive entry.");
            }
        }
    }

    private static async Task StageExistingPrivateFilesAsync(string root, string extracted, byte[] localDataKey,
        Func<string, IEnumerable<string>> enumerateManagedFiles, CancellationToken token)
    {
        foreach (var path in enumerateManagedFiles(root))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path);
            var target = Path.Combine(extracted, relative);
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (ProfileFileEncryption.IsEncrypted(bytes))
                throw new InvalidDataException("A local file belongs to a different protected profile.");
            await WriteManagedEntryAsync(target, relative, bytes, localDataKey, token).ConfigureAwait(false);
        }
    }

    private static async Task WriteManagedEntryAsync(string path, string relativePath, byte[] bytes, byte[]? key,
        CancellationToken token)
    {
        try
        {
            var stored = key is null ? bytes : ProfileFileEncryption.Encrypt(bytes, key, relativePath);
            await File.WriteAllBytesAsync(path, stored, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static bool IsDirectInboxEntry(string name) => name.StartsWith(DirectMessageLocalStore.Folder + "/",
        StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ResetDirectInboxAsync(Stream input, long length, string path,
        CancellationToken token)
    {
        await using var bounded = new ArchiveEntryStream(input, length);
        var candidate = await JsonSerializer
            .DeserializeAsync(bounded, DirectMessageJsonContext.Default.DirectInboxFile, token)
            .ConfigureAwait(false);
        if (bounded.Position != length)
            throw new InvalidDataException("Invalid direct-message inbox archive entry.");

        var inbox = DirectMessageLocalStore.PrepareForArchive(DirectMessageLocalStore.Validate(candidate, path));
        token.ThrowIfCancellationRequested();
        return JsonSerializer.SerializeToUtf8Bytes(inbox, DirectMessageJsonContext.Default.DirectInboxFile);
    }

    /// <summary>Bounds decompression before deserialization and rejects bytes beyond the ZIP entry's declared size.</summary>
    private sealed class ArchiveEntryStream : Stream
    {
        private readonly Stream _source;
        private long _remaining;

        public ArchiveEntryStream(Stream source, long length)
        {
            _source = source;
            Length = _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get; }

        public override long Position
        {
            get => Length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) =>
            CountRead(_source.Read(buffer[..ReadLimit(buffer.Length)]));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            CountRead(await _source.ReadAsync(buffer[..ReadLimit(buffer.Length)], cancellationToken)
                .ConfigureAwait(false));

        private int ReadLimit(int count) => (int)Math.Min(count, _remaining + 1);

        private int CountRead(int read)
        {
            if (read > _remaining) throw new InvalidDataException("Invalid archive entry length.");
            _remaining -= read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
