using System.Security.Cryptography;
using System.Text.Json;

namespace Rokat.Client.Core.Connections;

/// <summary>Stores server credentials and a profile data key, optionally protected by the profile password.</summary>
public sealed partial class PasswordCredentialStore : ITrustedCredentialStore, IAsyncDisposable
{
    private enum LocalProtectionTransition : byte
    {
        None = 0,
        EncryptionPending = 1,
        RemovalPending = 2
    }

    // Version 7 requires server identity pins and distinguishes portable snapshots.
    private static ReadOnlySpan<byte> ProtectedMagic => "ROKAT07"u8;

    // Version 6 stores the same current contexts without a password.
    private static ReadOnlySpan<byte> PasswordlessMagic => "ROKAT06"u8;
    private static ReadOnlySpan<byte> DeviceUnlockMagic => "ROKATD01"u8;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int ProtectedDataPrefixSize = KeySize + 1;
    private const int ProtectedHeaderSize = 7 + SaltSize;
    private const int NonceOffset = ProtectedHeaderSize;
    private const int TagOffset = NonceOffset + NonceSize;
    private const int PayloadOffset = TagOffset + TagSize;
    private const int PasswordlessPayloadOffset = 7 + SaltSize;
    private const int Iterations = 600_000;
    public const int MaximumFileSize = 16 * 1024 * 1024;
    public const int MinimumPasswordLength = 4;
    public const int MaximumPasswordLength = 1024;
    public const string DeviceUnlockFileName = "contexts.dat.device";

    public static int DeviceUnlockRecordSize =>
        DeviceUnlockMagic.Length + SaltSize + ProfileDeviceUnlock.WrappedKeySize;

    private readonly string _filePath;
    private readonly FileServerTrustStore _trustStore;
    private readonly string _deviceUnlockPath;
    private readonly ProfileDeviceUnlock? _deviceUnlock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _key;
    private byte[]? _salt;
    private byte[]? _localDataKey;
    private LocalProtectionTransition _localProtectionTransition;
    private bool _disposed;
    private bool _isPortable;

    public PasswordCredentialStore(string filePath, ProfileDeviceUnlock? deviceUnlock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _trustStore = new FileServerTrustStore(_filePath + ".trust");
        _deviceUnlockPath = _filePath + ".device";
        _deviceUnlock = deviceUnlock;
    }

    public bool Exists => File.Exists(_filePath);
    public bool IsLocalProtectionPending => _localProtectionTransition != LocalProtectionTransition.None;
    public bool IsPasswordRemovalPending => _localProtectionTransition == LocalProtectionTransition.RemovalPending;

    /// <summary>Indicates whether the opened store is protected by a password.</summary>
    public bool HasPassword
    {
        get
        {
            EnsureUnlocked();
            return _key is not null;
        }
    }

    public async Task CreateAsync(string? password, CancellationToken cancellationToken = default)
    {
        ValidatePassword(password);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? key = null;
        byte[]? localDataKey = null;
        byte[]? salt = null;
        try
        {
            EnsureLocked();
            if (!Exists && File.Exists(NetworkStatePath))
                throw new InvalidDataException("A profile Network journal exists without its vault.");
            salt = RandomNumberGenerator.GetBytes(SaltSize);
            if (password is null)
            {
                await WritePasswordlessAsync([], salt, false, cancellationToken).ConfigureAwait(false);
                _salt = salt;
                salt = null;
                return;
            }

            key = await DeriveKeyAsync(password, salt, cancellationToken).ConfigureAwait(false);
            localDataKey = RandomNumberGenerator.GetBytes(KeySize);
            await WriteProtectedAsync([], localDataKey, key, salt, overwrite: false,
                LocalProtectionTransition.EncryptionPending,
                cancellationToken).ConfigureAwait(false);
            await TryRememberDeviceAsync(key, salt).ConfigureAwait(false);
            _key = key;
            _salt = salt;
            _localDataKey = localDataKey;
            _localProtectionTransition = LocalProtectionTransition.EncryptionPending;
            key = salt = localDataKey = null;
        }
        finally
        {
            Clear(key);
            Clear(salt);
            Clear(localDataKey);
            _gate.Release();
        }
    }

    public async Task UnlockAsync(string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length > MaximumPasswordLength)
            throw new ArgumentException("The profile password is too long.", nameof(password));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? key = null;
        byte[]? salt = null;
        byte[]? envelope = null;
        byte[]? localDataKey = null;
        try
        {
            EnsureLocked();
            envelope = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (IsPasswordless(envelope)) throw new CryptographicException("The profile does not use a password.");
            salt = [.. envelope.AsSpan(7, SaltSize)];
            key = await DeriveKeyAsync(password, salt, cancellationToken).ConfigureAwait(false);
            var (_, openedLocalDataKey, protectionTransition) = DecryptProtected(envelope, key);
            localDataKey = openedLocalDataKey;
            cancellationToken.ThrowIfCancellationRequested();
            await TryRememberDeviceAsync(key, salt).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _key = key;
            _salt = salt;
            _localDataKey = localDataKey;
            _localProtectionTransition = protectionTransition;
            key = salt = localDataKey = null;
        }
        finally
        {
            Clear(envelope);
            Clear(key);
            Clear(salt);
            Clear(localDataKey);
            _gate.Release();
        }
    }

    /// <summary>Opens the published vault with the authentication already completed in restore staging.</summary>
    public Task UnlockRestoredAsync(PasswordCredentialStore stagedVault, CancellationToken cancellationToken) =>
        UnlockRestoredAsync(stagedVault, null, cancellationToken);

    /// <summary>Commits the verified files before installing their key in the live vault.</summary>
    public async Task UnlockRestoredAsync(PasswordCredentialStore stagedVault, Action? commitPublication,
        CancellationToken cancellationToken)
    {
        var (salt, key) = await stagedVault.CopyRestoreCredentialsAsync(cancellationToken).ConfigureAwait(false);
        var retainedSalt = salt;
        byte[]? localDataKey = null;
        byte[]? envelope = null;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureLocked();
                envelope = await ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!envelope.AsSpan(7, SaltSize).SequenceEqual(salt) || IsPasswordless(envelope) != key is null)
                    throw new InvalidDataException("The restored profile vault changed before activation.");

                var protectionTransition = LocalProtectionTransition.None;
                IReadOnlyList<StoredServerContext> restored;
                if (key is null)
                    restored = ReadPasswordless(envelope);
                else
                    (restored, localDataKey, protectionTransition) = DecryptProtected(envelope, key);

                if (_isPortable) throw new InvalidDataException("The restored profile has not been prepared.");

                var pins = restored.Select(context => ServerTrustPin.Create(context.ServerAddress,
                    context.InstanceId, context.ServerIdentityKey)).ToArray();
                await _trustStore.PublishAsync(pins, () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    commitPublication?.Invoke();
                    return Task.CompletedTask;
                }, cancellationToken).ConfigureAwait(false);
                _salt = salt;
                _key = key;
                _localDataKey = localDataKey;
                _localProtectionTransition = protectionTransition;
                retainedSalt = key = localDataKey = null;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            Clear(retainedSalt);
            Clear(key);
            Clear(localDataKey);
            Clear(envelope);
        }
    }

    private async Task<(byte[] Salt, byte[]? Key)> CopyRestoreCredentialsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            return ([.. _salt!], _key?.ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Opens a passwordless profile or one remembered by this device; false requires password entry.</summary>
    public Task<bool> TryUnlockOnDeviceAsync(CancellationToken cancellationToken = default) =>
        TryUnlockCoreAsync(allowRememberedDevice: true, cancellationToken);

    /// <summary>Opens an existing passwordless profile and returns false when it requires a password.</summary>
    public Task<bool> TryUnlockWithoutPasswordAsync(CancellationToken cancellationToken = default) =>
        TryUnlockCoreAsync(allowRememberedDevice: false, cancellationToken);

    private async Task<bool> TryUnlockCoreAsync(bool allowRememberedDevice, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? envelope = null;
        byte[]? salt = null;
        byte[]? sidecar = null;
        byte[]? key = null;
        byte[]? localDataKey = null;
        try
        {
            EnsureLocked();
            if (!Exists) return false;
            // Read and validate the vault outside the sidecar fallback handling. A damaged vault must
            // remain a visible data error instead of being mistaken for a missing device binding.
            envelope = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (IsPasswordless(envelope))
            {
                _ = ReadPasswordless(envelope);
                salt = [.. envelope.AsSpan(7, SaltSize)];
                cancellationToken.ThrowIfCancellationRequested();
                _salt = salt;
                salt = null;
                return true;
            }

            if (!allowRememberedDevice || _deviceUnlock is null) return false;
            salt = [.. envelope.AsSpan(7, SaltSize)];
            sidecar = await ReadDeviceSidecarAsync(salt, cancellationToken).ConfigureAwait(false);
            if (sidecar is null) return false;
            var wrapped = sidecar.AsSpan(DeviceUnlockMagic.Length + SaltSize).ToArray();
            try
            {
                key = await _deviceUnlock.TryUnwrapAsync(wrapped, salt, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Clear(wrapped);
            }

            if (key is null) return false;

            try
            {
                var (_, openedLocalDataKey, protectionTransition) = DecryptProtected(envelope, key);
                localDataKey = openedLocalDataKey;
                cancellationToken.ThrowIfCancellationRequested();
                _key = key;
                _salt = salt;
                _localDataKey = localDataKey;
                _localProtectionTransition = protectionTransition;
                key = salt = localDataKey = null;
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
        finally
        {
            Clear(envelope);
            Clear(salt);
            Clear(sidecar);
            Clear(key);
            Clear(localDataKey);
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<StoredServerContext>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Imports linked profiles idempotently without replacing profiles already saved on this device.</summary>
    public async Task<IReadOnlyList<StoredServerContext>> ImportLinkedProfilesAsync(
        IReadOnlyCollection<LinkedProfileCredential> profiles, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            var originalCount = contexts.Count;
            var transfer = ReadLinkedIdentity(profiles, contexts);
            var imported = new List<StoredServerContext>();
            var reported = new HashSet<(Guid InstanceId, Uri ServerAddress)>();
            foreach (var profile in profiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (profile.InstanceId == Guid.Empty || profile.UserId == Guid.Empty ||
                    string.IsNullOrWhiteSpace(profile.ProfileSecret) || string.IsNullOrWhiteSpace(profile.ProfileIdentityKey))
                    throw new ArgumentException("A linked profile is incomplete.", nameof(profiles));
                ValidateProfileIdentity(profile.ProfileIdentityKey);
                if (!ConnectionLinkParser.IsValidReference(profile.FirstConnectionLinkCode))
                    throw new InvalidDataException("Invalid first connection source.");
                _ = ServerTrustPin.Create(profile.ServerAddress, profile.InstanceId, profile.ServerIdentityKey);
                var address = ServerContext.NormalizeAddress(profile.ServerAddress);
                var existing = contexts.FirstOrDefault(context => context.InstanceId == profile.InstanceId ||
                                                                  context.ServerAddress == address);
                if (existing is not null)
                {
                    // Retry returns the original installation credentials. Never replace another profile or
                    // mint a new DeviceId on a repeated import.
                    if (existing.InstanceId != profile.InstanceId || existing.UserId != profile.UserId ||
                        existing.ServerAddress != address || existing.ProfileSecret != profile.ProfileSecret ||
                        existing.ProfileIdentityKey != profile.ProfileIdentityKey ||
                        existing.ServerIdentityKey != profile.ServerIdentityKey ||
                        existing.FirstConnectionLinkCode != profile.FirstConnectionLinkCode)
                        throw new InvalidDataException("A different profile is already saved for this server.");
                    if (reported.Add((existing.InstanceId, existing.ServerAddress))) imported.Add(existing);
                    continue;
                }

                var context = new StoredServerContext(address, profile.InstanceId, profile.DisplayName,
                    profile.ProfileSecret, null, profile.UserId, AutoConnect: false,
                    ServerName: profile.ServerName,
                    DeviceId: Guid.NewGuid(),
                    DeviceSecret: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                    ProfileIdentityKey: profile.ProfileIdentityKey, ServerIdentityKey: profile.ServerIdentityKey,
                    FirstConnectionLinkCode: profile.FirstConnectionLinkCode);
                contexts = [.. contexts, context];
                imported.Add(context);
                reported.Add((context.InstanceId, context.ServerAddress));
            }

            if (transfer is not null || contexts.Count > originalCount)
                await WriteWithIdentityAsync(contexts, transfer, cancellationToken).ConfigureAwait(false);
            return imported;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IReadOnlyList<StoredServerContext> contexts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isPortable) throw new InvalidDataException("The portable profile must be prepared before use.");
            await WriteCurrentAsync(contexts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Captures the portable profile vault and transfer key without any installation unlock material.</summary>
    public async Task<(byte[] Vault, byte[]? TransferKey)> CaptureForTransferAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? envelope = null;
        try
        {
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            await EnsureNetworkIdentityAsync(contexts, cancellationToken).ConfigureAwait(false);
            var archiveContexts = contexts.Where(context => !context.Hidden && context.InstanceId != Guid.Empty &&
                    (IsPortableBookmark(context) ||
                     context.UserId != Guid.Empty && !string.IsNullOrWhiteSpace(context.ProfileSecret)))
                .Select(context => context with
            {
                Session = null,
                AutoConnect = false,
                PendingConnectionLinkCode = IsPortableBookmark(context) ? context.PendingConnectionLinkCode : null,
                DeviceId = Guid.Empty,
                DeviceSecret = null,
                ProfileIdentityKey = IsPortableBookmark(context) ? null : context.ProfileIdentityKey
            }).ToArray();
            var pins = await _trustStore.LoadTrustPinsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var context in archiveContexts)
            {
                if (!IsPortableBookmark(context)) ValidateProfileIdentity(context.ProfileIdentityKey);
                if (!ConnectionLinkParser.IsValidReference(context.FirstConnectionLinkCode) ||
                    !ConnectionLinkParser.IsValidReference(context.PendingConnectionLinkCode))
                    throw new InvalidDataException("Invalid first connection source.");
                var pin = ServerTrustPin.Create(context.ServerAddress, context.InstanceId, context.ServerIdentityKey);
                if (!pins.Contains(pin)) throw new InvalidDataException("A profile has no matching server trust record.");
            }
            envelope = SerializeEnvelope(archiveContexts);
            var snapshot = (envelope, DeriveTransferKey());
            envelope = null;
            return snapshot;
        }
        finally
        {
            Clear(envelope);
            _gate.Release();
        }
    }

    /// <summary>Assigns fresh local device credentials to a verified imported profile snapshot.</summary>
    public async Task PrepareForRestoreAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadCoreAsync(cancellationToken, allowPortable: true).ConfigureAwait(false);
            if (!_isPortable) throw new InvalidDataException("A portable profile is required.");
            var network = _network?.Identity;
            if (_network?.LocalKey is not null || network?.SyncKey is not null)
                throw new InvalidDataException("A portable profile must not contain device or synchronization keys.");
            foreach (var context in contexts)
            {
                var bookmark = IsPortableBookmark(context);
                if (context.Hidden || context.InstanceId == Guid.Empty ||
                    (!bookmark && (context.UserId == Guid.Empty || string.IsNullOrWhiteSpace(context.ProfileSecret))) ||
                    context.Session is not null ||
                    context.DeviceId != Guid.Empty || context.DeviceSecret is not null ||
                    (bookmark && (context.ProfileIdentityKey is not null || context.FirstConnectionLinkCode is not null)) ||
                    (!bookmark && context.PendingConnectionLinkCode is not null) ||
                    !ConnectionLinkParser.IsValidReference(context.PendingConnectionLinkCode))
                    throw new InvalidDataException("A portable profile must contain only profile credentials.");
                if (!bookmark) ValidateProfileIdentity(context.ProfileIdentityKey);
                if (!ConnectionLinkParser.IsValidReference(context.FirstConnectionLinkCode))
                    throw new InvalidDataException("Invalid first connection source.");
                _ = ServerTrustPin.Create(context.ServerAddress, context.InstanceId, context.ServerIdentityKey);
            }
            var restored = contexts.Select(context => context with
            {
                AutoConnect = !IsPortableBookmark(context),
                DeviceId = Guid.NewGuid(),
                DeviceSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ProfileIdentityKey = context.ProfileIdentityKey ?? CreateProfileIdentity()
            }).ToArray();
            await WriteWithIdentityAsync(restored, network, cancellationToken).ConfigureAwait(false);
            _isPortable = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsPortableBookmark(StoredServerContext context) =>
        context.UserId == Guid.Empty && string.IsNullOrWhiteSpace(context.ProfileSecret) && context.Session is null;

    /// <summary>Validates the canonical private P-256 key used for a profile.</summary>
    public static void ValidateProfileIdentity(string? profileKey)
    {
        if (string.IsNullOrWhiteSpace(profileKey))
            throw new InvalidDataException("Missing profile identity.");
        byte[]? bytes = null;
        try
        {
            bytes = Convert.FromBase64String(profileKey);
            if (Convert.ToBase64String(bytes) != profileKey)
                throw new InvalidDataException("Invalid profile identity.");
            using var identity = ECDsa.Create();
            identity.ImportPkcs8PrivateKey(bytes, out var read);
            if (read != bytes.Length ||
                identity.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new InvalidDataException("Invalid profile identity.");
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new InvalidDataException("Invalid profile identity.", exception);
        }
        finally
        {
            Clear(bytes);
        }
    }

    private static string CreateProfileIdentity()
    {
        using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = identity.ExportPkcs8PrivateKey();
        try { return Convert.ToBase64String(bytes); }
        finally { Clear(bytes); }
    }

    private byte[] SerializeEnvelope(IReadOnlyList<StoredServerContext> contexts)
    {
        var serialized = SerializeContexts(contexts, portable: true);
        try
        {
            if (_key is null)
            {
                if (serialized.Length > MaximumFileSize - PasswordlessPayloadOffset)
                    throw new InvalidDataException("The profile store is too large.");
                var result = new byte[PasswordlessPayloadOffset + serialized.Length];
                PasswordlessMagic.CopyTo(result);
                _salt!.CopyTo(result, PasswordlessMagic.Length);
                serialized.CopyTo(result, PasswordlessPayloadOffset);
                return result;
            }

            var plaintext = new byte[ProtectedDataPrefixSize + serialized.Length];
            try
            {
                _localDataKey!.CopyTo(plaintext, 0);
                plaintext[KeySize] = (byte)_localProtectionTransition;
                serialized.CopyTo(plaintext, ProtectedDataPrefixSize);
                var result = new byte[PayloadOffset + plaintext.Length];
                ProtectedMagic.CopyTo(result);
                _salt!.CopyTo(result, ProtectedMagic.Length);
                RandomNumberGenerator.Fill(result.AsSpan(NonceOffset, NonceSize));
                using var cipher = new AesGcm(_key, TagSize);
                cipher.Encrypt(result.AsSpan(NonceOffset, NonceSize), plaintext,
                    result.AsSpan(PayloadOffset), result.AsSpan(TagOffset, TagSize), result.AsSpan(0, TagOffset));
                return result;
            }
            finally
            {
                Clear(plaintext);
            }
        }
        finally
        {
            Clear(serialized);
        }
    }

    /// <summary>Returns a copy of the key used to protect local profile data, or null for a passwordless profile.</summary>
    public async Task<byte[]?> GetLocalDataKeyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            return _localDataKey?.ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Commits completion after local profile files have been converted to their target protection state.</summary>
    public async Task CompleteLocalProtectionAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            if (_localProtectionTransition == LocalProtectionTransition.None) return;
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (_localProtectionTransition == LocalProtectionTransition.RemovalPending)
            {
                var newSalt = RandomNumberGenerator.GetBytes(SaltSize);
                try
                {
                    await WritePasswordlessAsync(contexts, newSalt, overwrite: true, cancellationToken)
                        .ConfigureAwait(false);
                    Clear(_key);
                    Clear(_salt);
                    Clear(_localDataKey);
                    _key = null;
                    _salt = newSalt;
                    _localDataKey = null;
                    _localProtectionTransition = LocalProtectionTransition.None;
                    newSalt = null;
                    TryDeleteDeviceSidecar();
                }
                finally
                {
                    Clear(newSalt);
                }

                return;
            }

            await WriteProtectedAsync(contexts, _localDataKey!, _key!, _salt!, overwrite: true,
                LocalProtectionTransition.None, cancellationToken).ConfigureAwait(false);
            _localProtectionTransition = LocalProtectionTransition.None;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Derives the profile transfer key after the profile password has unlocked the vault.</summary>
    public async Task<byte[]?> GetTransferKeyAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            return DeriveTransferKey();
        }
        finally
        {
            _gate.Release();
        }
    }

    private byte[]? DeriveTransferKey() =>
        _key is null ? null : HMACSHA256.HashData(_key, "Rokat profile transfer key v1"u8);

    public Task<bool> TryBeginPasswordRemovalAsync(string currentPassword,
        CancellationToken cancellationToken = default) =>
        TryBeginPasswordRemovalAsync(currentPassword, null, cancellationToken);

    /// <summary>Authenticates password removal and validates the existing files before recording the transition.</summary>
    public async Task<bool> TryBeginPasswordRemovalAsync(string currentPassword,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task>? validateFiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentPassword);
        if (currentPassword.Length is 0 or > MaximumPasswordLength) return false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? currentKey = null;
        byte[]? validationKey = null;
        try
        {
            EnsureUnlocked();
            if (_key is null || _localProtectionTransition == LocalProtectionTransition.EncryptionPending)
                return false;
            currentKey = await DeriveKeyAsync(currentPassword, _salt!, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(currentKey, _key)) return false;
            if (_localProtectionTransition == LocalProtectionTransition.RemovalPending) return true;

            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (validateFiles is not null)
            {
                validationKey = [.. _localDataKey!];
                await validateFiles(validationKey, cancellationToken).ConfigureAwait(false);
            }

            await WriteProtectedAsync(contexts, _localDataKey!, _key, _salt!, overwrite: true,
                LocalProtectionTransition.RemovalPending, cancellationToken).ConfigureAwait(false);
            _localProtectionTransition = LocalProtectionTransition.RemovalPending;
            return true;
        }
        finally
        {
            Clear(currentKey);
            Clear(validationKey);
            _gate.Release();
        }
    }

    /// <summary>Sets a profile password or changes it after verifying the current password.</summary>
    public async Task<bool> TrySetPasswordAsync(string? currentPassword, string newPassword,
        CancellationToken cancellationToken = default)
    {
        ValidatePassword(newPassword);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? currentKey = null;
        byte[]? newKey = null;
        byte[]? newSalt = null;
        byte[]? newLocalDataKey = null;
        try
        {
            if (_localProtectionTransition == LocalProtectionTransition.RemovalPending) return false;
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (_key is { } existingKey)
            {
                if (string.IsNullOrEmpty(currentPassword) || currentPassword.Length > MaximumPasswordLength)
                    return false;
                currentKey = await DeriveKeyAsync(currentPassword, _salt!, cancellationToken).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(currentKey, existingKey)) return false;
            }
            else if (!string.IsNullOrEmpty(currentPassword))
            {
                return false;
            }

            newSalt = RandomNumberGenerator.GetBytes(SaltSize);
            newKey = await DeriveKeyAsync(newPassword, newSalt, cancellationToken).ConfigureAwait(false);
            var protectionTransition = _localDataKey is null ||
                                       _localProtectionTransition == LocalProtectionTransition.EncryptionPending
                ? LocalProtectionTransition.EncryptionPending
                : LocalProtectionTransition.None;
            newLocalDataKey = _localDataKey?.ToArray() ?? RandomNumberGenerator.GetBytes(KeySize);
            await WriteProtectedAsync(contexts, newLocalDataKey, newKey, newSalt, overwrite: true, protectionTransition,
                    cancellationToken)
                .ConfigureAwait(false);
            await TryRememberDeviceAsync(newKey, newSalt).ConfigureAwait(false);

            Clear(_key);
            Clear(_salt);
            Clear(_localDataKey);
            _key = newKey;
            _salt = newSalt;
            _localDataKey = newLocalDataKey;
            _localProtectionTransition = protectionTransition;
            newKey = newSalt = newLocalDataKey = null;
            return true;
        }
        finally
        {
            Clear(currentKey);
            Clear(newKey);
            Clear(newSalt);
            Clear(newLocalDataKey);
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<StoredServerContext>> LoadCoreAsync(CancellationToken cancellationToken,
        bool allowPortable = false)
    {
        var envelope = await ReadCurrentEnvelopeAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<StoredServerContext> contexts;
            if (_key is null) contexts = ReadPasswordless(envelope);
            else
            {
                var (opened, localDataKey, _) = DecryptProtected(envelope, _key);
                Clear(localDataKey);
                contexts = opened;
            }
            if (_isPortable && !allowPortable)
                throw new InvalidDataException("The portable profile must be prepared before use.");
            return contexts;
        }
        finally
        {
            Clear(envelope);
        }
    }

    private async Task<byte[]> ReadCurrentEnvelopeAsync(CancellationToken cancellationToken)
    {
        EnsureUnlocked();
        var envelope = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (envelope.AsSpan(7, SaltSize).SequenceEqual(_salt) && IsPasswordless(envelope) == _key is null)
            return envelope;
        Clear(envelope);
        throw new InvalidDataException("The profile store has changed. Restart and unlock it again.");
    }

    private async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        if (stream.Length is <= PasswordlessPayloadOffset or > MaximumFileSize)
            throw new InvalidDataException("The profile store format is invalid.");
        var envelope = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (IsPasswordless(envelope) ||
            (envelope.AsSpan(0, ProtectedMagic.Length).SequenceEqual(ProtectedMagic) && envelope.Length > PayloadOffset))
            return envelope;

        Clear(envelope);
        throw new InvalidDataException("The profile store version or format is unsupported.");
    }

    private async Task<byte[]?> ReadDeviceSidecarAsync(byte[] salt, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(_deviceUnlockPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous);
            var expectedLength = DeviceUnlockRecordSize;
            if (stream.Length != expectedLength)
                return null;

            var sidecar = new byte[expectedLength];
            await stream.ReadExactlyAsync(sidecar, cancellationToken).ConfigureAwait(false);
            if (sidecar.AsSpan(0, DeviceUnlockMagic.Length).SequenceEqual(DeviceUnlockMagic) &&
                sidecar.AsSpan(DeviceUnlockMagic.Length, SaltSize).SequenceEqual(salt))
                return sidecar;

            Clear(sidecar);
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task TryRememberDeviceAsync(byte[] key, byte[] salt)
    {
        if (_deviceUnlock is null) return;
        byte[]? wrapped = null;
        byte[]? sidecar = null;
        try
        {
            wrapped = await _deviceUnlock.WrapAsync(key, salt, CancellationToken.None).ConfigureAwait(false);
            if (wrapped.Length != ProfileDeviceUnlock.WrappedKeySize || wrapped.All(value => value == 0)) return;
            sidecar = new byte[DeviceUnlockMagic.Length + SaltSize + wrapped.Length];
            DeviceUnlockMagic.CopyTo(sidecar);
            salt.CopyTo(sidecar, DeviceUnlockMagic.Length);
            wrapped.CopyTo(sidecar, DeviceUnlockMagic.Length + SaltSize);
            await WriteDeviceSidecarAsync(sidecar).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Device unlock is best effort: a hardware or filesystem problem must not block password use.
        }
        finally
        {
            Clear(wrapped);
            Clear(sidecar);
        }
    }

    private async Task WriteDeviceSidecarAsync(byte[] sidecar)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_deviceUnlockPath)!);
        var temporaryPath = _deviceUnlockPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await stream.WriteAsync(sidecar, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            File.Move(temporaryPath, _deviceUnlockPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private void TryDeleteDeviceSidecar()
    {
        try
        {
            File.Delete(_deviceUnlockPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The new vault salt makes any remaining device record unusable.
        }
    }

    private (IReadOnlyList<StoredServerContext> Contexts, byte[] LocalDataKey,
        LocalProtectionTransition ProtectionTransition)
        DecryptProtected(
            byte[] envelope, byte[] key)
    {
        var plaintext = new byte[envelope.Length - PayloadOffset];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(envelope.AsSpan(NonceOffset, NonceSize), envelope.AsSpan(PayloadOffset),
                envelope.AsSpan(TagOffset, TagSize), plaintext, envelope.AsSpan(0, TagOffset));
            if (plaintext.Length <= ProtectedDataPrefixSize ||
                plaintext[KeySize] > (byte)LocalProtectionTransition.RemovalPending)
                throw new InvalidDataException("The protected profile data is invalid.");
            var localDataKey = plaintext.AsSpan(0, KeySize).ToArray();
            try
            {
                return (DeserializeContexts(plaintext.AsSpan(ProtectedDataPrefixSize)), localDataKey,
                    (LocalProtectionTransition)plaintext[KeySize]);
            }
            catch
            {
                Clear(localDataKey);
                throw;
            }
        }
        finally
        {
            Clear(plaintext);
        }
    }

    private static bool IsPasswordless(byte[] envelope) =>
        envelope.AsSpan(0, PasswordlessMagic.Length).SequenceEqual(PasswordlessMagic);

    private List<StoredServerContext> ReadPasswordless(byte[] envelope) =>
        DeserializeContexts(envelope.AsSpan(PasswordlessPayloadOffset));

    private List<StoredServerContext> DeserializeContexts(ReadOnlySpan<byte> content)
    {
        try
        {
            var payload = JsonSerializer.Deserialize(content, ProfileStoreJsonContext.Default.ProfileVaultContents)
                          ?? throw new InvalidDataException("Invalid profile vault.");
            if (payload.Contexts is null || payload.Network is null)
                throw new InvalidDataException("Incomplete profile vault.");
            ValidateIdentity(payload.Network.Identity);
            if (payload.Network.LocalKey is not null and not { Length: 32 })
                throw new InvalidDataException("Invalid local encryption key.");
            var result = Normalize(payload.Contexts);
            ValidateContexts(result, requireLocal: !payload.Portable);
            _isPortable = payload.Portable;
            _network = payload.Network;
            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The profile store content is invalid.", exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The profile store content is invalid.", exception);
        }
    }

    private async Task WritePasswordlessAsync(IReadOnlyList<StoredServerContext> contexts, byte[] salt,
        bool overwrite, CancellationToken cancellationToken)
    {
        var plaintext = SerializeContexts(contexts);
        try
        {
            if (plaintext.Length > MaximumFileSize - PasswordlessPayloadOffset)
                throw new InvalidDataException("The profile store is too large.");
            var envelope = new byte[PasswordlessPayloadOffset + plaintext.Length];
            PasswordlessMagic.CopyTo(envelope);
            salt.CopyTo(envelope, PasswordlessMagic.Length);
            plaintext.CopyTo(envelope, PasswordlessPayloadOffset);
            try
            {
                await WriteFileAsync(envelope, overwrite, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Clear(envelope.AsSpan(PasswordlessPayloadOffset));
            }
        }
        finally
        {
            Clear(plaintext);
        }
    }

    private async Task WriteProtectedAsync(IReadOnlyList<StoredServerContext> contexts, byte[] localDataKey,
        byte[] key, byte[] salt, bool overwrite, LocalProtectionTransition protectionTransition,
        CancellationToken cancellationToken)
    {
        var serializedContexts = SerializeContexts(contexts);
        var plaintext = new byte[ProtectedDataPrefixSize + serializedContexts.Length];
        try
        {
            if (plaintext.Length > MaximumFileSize - PayloadOffset)
                throw new InvalidDataException("The profile store is too large.");
            localDataKey.CopyTo(plaintext, 0);
            plaintext[KeySize] = (byte)protectionTransition;
            serializedContexts.CopyTo(plaintext, ProtectedDataPrefixSize);
            var envelope = new byte[PayloadOffset + plaintext.Length];
            ProtectedMagic.CopyTo(envelope);
            salt.CopyTo(envelope, ProtectedMagic.Length);
            RandomNumberGenerator.Fill(envelope.AsSpan(NonceOffset, NonceSize));
            try
            {
                using var cipher = new AesGcm(key, TagSize);
                cipher.Encrypt(envelope.AsSpan(NonceOffset, NonceSize), plaintext,
                    envelope.AsSpan(PayloadOffset), envelope.AsSpan(TagOffset, TagSize),
                    envelope.AsSpan(0, TagOffset));
                await WriteFileAsync(envelope, overwrite, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Clear(envelope.AsSpan(PayloadOffset));
            }
        }
        finally
        {
            Clear(serializedContexts);
            Clear(plaintext);
        }
    }

    private async Task WriteFileAsync(byte[] envelope, bool overwrite, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var temporaryPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await stream.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _filePath, overwrite);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private async Task WriteCurrentAsync(IReadOnlyList<StoredServerContext> contexts,
        CancellationToken cancellationToken)
    {
        EnsureUnlocked();
        if (_key is not null)
        {
            await WriteProtectedAsync(contexts, _localDataKey!, _key, _salt!, overwrite: true,
                    _localProtectionTransition,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await WritePasswordlessAsync(contexts, _salt!, true, cancellationToken).ConfigureAwait(false);
    }

    private static List<StoredServerContext> Normalize(IReadOnlyList<StoredServerContext> contexts)
    {
        return
        [
            .. contexts.Select(context => context is null
                ? throw new InvalidDataException("The profile store contains an invalid server context.")
                : context with { ServerAddress = ServerContext.NormalizeAddress(context.ServerAddress) })
        ];
    }

    private static void ValidatePassword(string? password)
    {
        if (password is not null && (password.Length < MinimumPasswordLength ||
                                     password.Length > MaximumPasswordLength ||
                                     string.IsNullOrWhiteSpace(password)))
            throw new ArgumentException("The profile password length is invalid.", nameof(password));
    }

    private static Task<byte[]> DeriveKeyAsync(string password, byte[] salt, CancellationToken cancellationToken)
    {
        return Task.Run(() => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize),
            cancellationToken);
    }

    private static void Clear(byte[]? bytes)
    {
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }

    private static void Clear(Span<byte> bytes) => CryptographicOperations.ZeroMemory(bytes);

    private void EnsureUnlocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_salt is null) throw new InvalidOperationException("The profile store is locked.");
    }

    private void EnsureLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_salt is not null) throw new InvalidOperationException("The profile store is already unlocked.");
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _network?.Clear();
            _network = null;
            Clear(_key);
            Clear(_salt);
            Clear(_localDataKey);
            _key = _salt = _localDataKey = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
