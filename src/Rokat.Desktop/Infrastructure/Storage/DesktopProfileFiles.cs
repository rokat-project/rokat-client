using System.Security.Cryptography;
using Rokat.Client.Core;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Infrastructure.Storage;

/// <summary>Reads and atomically writes private profile files in the mode of the unlocked profile.</summary>
internal static class DesktopProfileFiles
{
    private static readonly Lock Gate = new();

    private static string? _root;
    private static byte[]? _key;
    private static bool _ready;
    private static long _generation;

    public static IProfileFileAccess Adapter { get; } = new FileAccessAdapter();
    internal static SemaphoreSlim ProtectionGate { get; } = new(1, 1);

    public static bool IsOpen
    {
        get
        {
            lock (Gate) return _ready && IsCurrentRoot;
        }
    }

    public static async Task OpenAsync(PasswordCredentialStore store, CancellationToken token)
    {
        var generation = CurrentGeneration;
        await ProtectionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await LoadProtectionAsync(store, generation, token).ConfigureAwait(false);
        }
        finally
        {
            ProtectionGate.Release();
        }
    }

    public static async Task<bool> SetPasswordAsync(PasswordCredentialStore store, string? currentPassword,
        string newPassword, CancellationToken token)
    {
        var generation = CurrentGeneration;
        await ProtectionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!await store.TrySetPasswordAsync(currentPassword, newPassword, token).ConfigureAwait(false))
                return false;
            // The vault has committed the key. Finish publication, or let the next unlock resume it.
            await LoadProtectionAsync(store, generation, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            ProtectionGate.Release();
        }
    }

    public static async Task<bool> RemovePasswordAsync(PasswordCredentialStore store, string currentPassword,
        CancellationToken token)
    {
        var generation = CurrentGeneration;
        await ProtectionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var root = DesktopDataDirectory.Root;
            if (!await store.TryBeginPasswordRemovalAsync(currentPassword,
                (key, validationToken) => Task.Run(() =>
                    {
                        lock (Gate)
                        {
                            if (_generation != generation) throw new IOException("The profile files were closed.");
                            ConvertExistingFiles(root, key.Span, removingPassword: true, validationToken,
                                validateOnly: true);
                        }
                    }, validationToken), token).ConfigureAwait(false))
                return false;
            // Persisted removal can finish on the next unlock if the profile closes during conversion.
            await LoadProtectionAsync(store, generation, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            ProtectionGate.Release();
        }
    }

    private static long CurrentGeneration
    {
        get
        {
            lock (Gate) return _generation;
        }
    }

    private static async Task LoadProtectionAsync(PasswordCredentialStore store, long generation,
        CancellationToken token)
    {
        var key = await store.GetLocalDataKeyAsync(token).ConfigureAwait(false);
        var root = DesktopDataDirectory.Root;
        var protectionPending = store.IsLocalProtectionPending;
        var removingPassword = store.IsPasswordRemovalPending;
        try
        {
            await Task.Run(() =>
            {
                lock (Gate)
                {
                    if (_generation != generation) throw new IOException("The profile files were closed.");
                    ClearKey();
                    _root = root;
                    _ready = false;
                    _key = key;
                    key = null;
                    if (protectionPending) ConvertExistingFiles(root, _key!, removingPassword, token);
                }
            }, token).ConfigureAwait(false);
            if (protectionPending) await store.CompleteLocalProtectionAsync(token).ConfigureAwait(false);
            lock (Gate)
            {
                if (_generation != generation) throw new IOException("The profile files were closed.");
                if (removingPassword) ClearKey();
                _ready = true;
            }
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public static void Close()
    {
        lock (Gate)
        {
            ClearKey();
            _ready = false;
            _generation++;
        }
    }

    private static void ClearKey()
    {
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
    }

    internal static string ReadStatePath(Uri address, Guid instanceId, Guid userId)
    {
        var origin = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(address.AbsoluteUri)));
        return DesktopDataDirectory.File(Path.Combine("read-state", origin, $"{instanceId:N}-{userId:N}.json"));
    }

    internal static string CatalogUploadPath(Uri address, Guid instanceId, Guid userId)
    {
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{address}|{instanceId}|{userId}|{FileUploadScope.Catalog}")));
        return DesktopDataDirectory.File($"file-transfers-{key}.json");
    }

    /// <summary>Discards channel state and upload checkpoints without touching inboxes or user downloads.</summary>
    internal static void ForgetServer(Uri address, Guid instanceId, Guid userId)
    {
        lock (Gate)
        {
            if (!_ready || !IsCurrentRoot || instanceId == Guid.Empty || userId == Guid.Empty) return;
            var state = ReadStatePath(address, instanceId, userId);
            var drafts = DesktopDataDirectory.File(Path.Combine("voice-drafts", $"{instanceId:N}-{userId:N}"));
            if (IsLocalDirectory(Path.GetDirectoryName(state)!)) File.Delete(state);
            if (IsLocalDirectory(drafts)) VoiceMessageRecorder.CleanupAbandonedDrafts(drafts);
            File.Delete(CatalogUploadPath(address, instanceId, userId));
        }

        static bool IsLocalDirectory(string directory)
        {
            var parent = Path.GetDirectoryName(directory)!;
            return Directory.Exists(parent) && !File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint) &&
                   Directory.Exists(directory) && !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint);
        }
    }

    public static byte[] Read(string path) => Read(path, out _);

    private static byte[] Read(string path, out long storedLength)
    {
        lock (Gate)
        {
            var relative = RelativePath(path);
            var key = IsManaged(relative) ? GetKey() : null;
            var stored = File.ReadAllBytes(path);
            storedLength = stored.LongLength;
            if (key is null)
            {
                return ProfileFileEncryption.IsEncrypted(stored)
                    ? throw new IOException("The profile files are locked.")
                    : stored;
            }

            try
            {
                return ProfileFileEncryption.Decrypt(stored, key, relative);
            }
            catch (InvalidDataException error)
            {
                throw new IOException("The protected profile file could not be opened.", error);
            }
        }
    }

    public static void Write(string path, ReadOnlySpan<byte> data)
    {
        WriteCore(path, data, replace: true, durable: false, CancellationToken.None);
    }

    public static Task<long> WriteAsync(string path, byte[] data, bool replace, CancellationToken token)
    {
        return Task.Run(() => WriteCore(path, data, replace, durable: true, token), token);
    }

    private static long WriteCore(string path, ReadOnlySpan<byte> data, bool replace, bool durable,
        CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            var relative = RelativePath(path);
            var key = IsManaged(relative) ? GetKey() : null;
            if (key is null && File.Exists(path) && HasEncryptedHeader(path))
                throw new IOException("The profile files are locked.");
            var encrypted = key is null ? null : ProfileFileEncryption.Encrypt(data, key, relative);
            return WriteAtomically(path, encrypted ?? data, replace, durable, token);
        }
    }

    private static bool IsCurrentRoot =>
        string.Equals(_root, DesktopDataDirectory.Root, StringComparison.OrdinalIgnoreCase);

    private static byte[]? GetKey()
    {
        if (!IsCurrentRoot) return null;
        return !_ready ? throw new IOException("The profile files are waiting for protection to finish.") : _key;
    }

    private static string RelativePath(string path) => Path.GetRelativePath(DesktopDataDirectory.Root, path);

    public static bool IsManaged(string relativePath)
        => ProfileFileCatalog.IsManaged(relativePath);

    private static void ConvertExistingFiles(string root, ReadOnlySpan<byte> key, bool removingPassword,
        CancellationToken token, bool validateOnly = false)
    {
        foreach (var path in EnumerateManagedFiles(root))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path);
            var encrypted = HasEncryptedHeader(path);
            if (validateOnly && !encrypted)
                throw new InvalidDataException("A protected profile file has an invalid format.");
            if (encrypted != removingPassword) continue;
            var data = File.ReadAllBytes(path);
            byte[]? converted = null;
            try
            {
                converted = removingPassword
                    ? ProfileFileEncryption.Decrypt(data, key, relative)
                    : ProfileFileEncryption.Encrypt(data, key, relative);
                if (!validateOnly) WriteAtomically(path, converted, replace: true, durable: true, token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
                if (converted is not null) CryptographicOperations.ZeroMemory(converted);
            }
        }
    }

    public static IEnumerable<string> EnumerateManagedFiles(string root) =>
        ProfileFileCatalog.EnumerateManagedFiles(root);

    private static bool HasEncryptedHeader(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[8];
        var length = stream.ReadAtLeast(header, header.Length, false);
        return ProfileFileEncryption.IsEncrypted(header[..length]);
    }

    private static long WriteAtomically(string path, ReadOnlySpan<byte> bytes, bool replace, bool durable,
        CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                if (durable) stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, replace);
            return bytes.Length;
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Routes client-core preference IO through the active desktop profile.</summary>
    private sealed class FileAccessAdapter : IProfileFileAccess
    {
        byte[] IProfileFileAccess.Read(string path) => DesktopProfileFiles.Read(path);

        byte[] IProfileFileAccess.Read(string path, out long storedLength) =>
            DesktopProfileFiles.Read(path, out storedLength);

        void IProfileFileAccess.Write(string path, ReadOnlySpan<byte> data) => DesktopProfileFiles.Write(path, data);

        Task<long> IProfileFileAccess.WriteDurableAsync(string path, byte[] data, bool replace,
            CancellationToken cancellationToken) =>
            WriteAsync(path, data, replace, cancellationToken);
    }
}
