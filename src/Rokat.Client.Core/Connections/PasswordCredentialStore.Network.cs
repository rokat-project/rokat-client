using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rokat.Client.Core.Connections;

/// <summary>Holds the stable vote identity and optional authority for synchronization with server copies.</summary>
public sealed record NetworkLinkIdentity(byte[] VoteSeed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid Generation = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? SyncKey = null,
    bool Participating = true, long DecisionRevision = 0)
{
    internal NetworkLinkIdentity Copy() => this with { VoteSeed = [.. VoteSeed], SyncKey = SyncKey?.ToArray() };
    public override string ToString() => nameof(NetworkLinkIdentity);
}

/// <summary>Protects device-local sync data with a key stored alongside the ordinary profile credentials.</summary>
public sealed record NetworkVaultKeys(NetworkLinkIdentity Identity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? LocalKey = null)
{
    internal void Clear()
    {
        if (LocalKey is not null) CryptographicOperations.ZeroMemory(LocalKey);
        if (Identity.SyncKey is not null) CryptographicOperations.ZeroMemory(Identity.SyncKey);
        CryptographicOperations.ZeroMemory(Identity.VoteSeed);
    }

    public override string ToString() => nameof(NetworkVaultKeys);
}

internal sealed record ProfileVaultContents(List<StoredServerContext> Contexts, NetworkVaultKeys Network,
    [property: JsonRequired] bool Portable);

public sealed partial class PasswordCredentialStore
{
    private NetworkVaultKeys? _network;
    public string NetworkStatePath => _filePath + ".network";

    /// <summary>Reads an existing identity for a recovery retry without creating or changing any credentials.</summary>
    public async Task<NetworkLinkIdentity?> ReadNetworkIdentityAsync(CancellationToken token = default) =>
        (await ReadNetworkSnapshotAsync(token).ConfigureAwait(false)).Identity;

    /// <summary>Reads credentials and the identity imported with them under the same vault lock.</summary>
    public async Task<(IReadOnlyList<StoredServerContext> Contexts, NetworkLinkIdentity? Identity)>
        ReadNetworkSnapshotAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var contexts = await LoadCoreAsync(token).ConfigureAwait(false);
            return (contexts, _network?.Identity.Copy());
        }
        finally { _gate.Release(); }
    }

    /// <summary>Publishes a complete, verified first-install vault only after its local journal is durable.</summary>
    public async Task<IReadOnlyList<StoredServerContext>> CreateNetworkProfileAsync(
        Func<PasswordCredentialStore, CancellationToken, Task<IReadOnlyList<StoredServerContext>>> prepare,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        var temporary = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using var staged = new PasswordCredentialStore(temporary);
        try
        {
            await staged.CreateAsync(null, token).ConfigureAwait(false);
            var profiles = await prepare(staged, token).ConfigureAwait(false);
            var pins = (await staged.LoadAsync(token).ConfigureAwait(false))
                .Select(item => ServerTrustPin.Create(item.ServerAddress, item.InstanceId, item.ServerIdentityKey))
                .ToArray();
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                EnsureLocked();
                if (Exists || File.Exists(NetworkStatePath) || profiles.Count == 0)
                    throw new InvalidDataException("A saved profile or Network journal exists.");
                await _trustStore.PublishAsync(pins, () =>
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(staged.NetworkStatePath, NetworkStatePath, false);
                    try { File.Move(temporary, _filePath, false); }
                    catch
                    {
                        File.Move(NetworkStatePath, staged.NetworkStatePath, false);
                        throw;
                    }
                    return Task.CompletedTask;
                }, token).ConfigureAwait(false);
                _salt = [.. staged._salt!];
            }
            finally { _gate.Release(); }
            return profiles;
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(staged.NetworkStatePath);
        }
    }

    /// <summary>Creates the vote seed once even if the device has disabled profile backup.</summary>
    public async Task<NetworkVaultKeys> GetNetworkKeysAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            await EnsureNetworkIdentityAsync(contexts, cancellationToken).ConfigureAwait(false);
            return new NetworkVaultKeys(_network!.Identity.Copy(), [.. _network.LocalKey!]);
        }
        finally { _gate.Release(); }
    }

    public Task SaveNetworkIdentityAsync(NetworkLinkIdentity identity, CancellationToken cancellationToken = default) =>
        SaveNetworkIdentityAsync(identity, null, cancellationToken);

    /// <summary>Commits the restored identity without replacing the device-local key.</summary>
    public async Task SaveNetworkIdentityAsync(NetworkLinkIdentity identity, byte[]? provisionalSeed,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(identity);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (_network is null || !CryptographicOperations.FixedTimeEquals(_network.Identity.VoteSeed, identity.VoteSeed) &&
                !(_network.Identity.SyncKey is null && identity.SyncKey is not null && provisionalSeed is not null &&
                  CryptographicOperations.FixedTimeEquals(_network.Identity.VoteSeed, provisionalSeed)))
                throw new InvalidDataException("Network identity changed.");
            await WriteWithIdentityAsync(contexts, identity, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureNetworkIdentityAsync(IReadOnlyList<StoredServerContext> contexts, CancellationToken token)
    {
        if (_network?.LocalKey is not null) return;
        var identity = _network?.Identity ?? new NetworkLinkIdentity(RandomNumberGenerator.GetBytes(32));
        await WriteWithIdentityAsync(contexts, identity, token).ConfigureAwait(false);
    }

    private async Task WriteWithIdentityAsync(IReadOnlyList<StoredServerContext> contexts,
        NetworkLinkIdentity? identity, CancellationToken token)
    {
        var original = _network;
        if (identity is not null)
            _network = new NetworkVaultKeys(identity.Copy(), original?.LocalKey ?? RandomNumberGenerator.GetBytes(32));
        try { await WriteCurrentAsync(contexts, token).ConfigureAwait(false); }
        catch
        {
            _network = original;
            throw;
        }
    }

    private NetworkLinkIdentity? ReadLinkedIdentity(IReadOnlyCollection<LinkedProfileCredential> profiles,
        IReadOnlyList<StoredServerContext> contexts)
    {
        var links = profiles.Where(profile => profile.Network is not null).ToArray();
        if (links.Length == 0) return null;
        if (links.Length != 1) throw new InvalidDataException("Ambiguous Network identity.");
        var incoming = links[0].Network!;
        ValidateIdentity(incoming);
        if (_network is null) return incoming;
        var current = _network.Identity;
        var sameSeed = CryptographicOperations.FixedTimeEquals(current.VoteSeed, incoming.VoteSeed);
        if (!sameSeed)
        {
            // Profile import verifies each overlapping authority below. Never replace an established
            // local Network identity merely because a different set of registrations was added to this device.
            if (current.SyncKey is not null || contexts.Count != 0 &&
                !profiles.Any(link => contexts.Any(local => link.InstanceId == local.InstanceId &&
                    link.UserId == local.UserId && link.ProfileSecret == local.ProfileSecret &&
                    link.ProfileIdentityKey == local.ProfileIdentityKey))) return null;
        }
        // Importing an earlier copy must not restore an outdated recovery key or participation choice.
        var winner = incoming.DecisionRevision > current.DecisionRevision ||
                     incoming.DecisionRevision == current.DecisionRevision && !incoming.Participating
            ? incoming : current;
        var keys = !sameSeed || current.SyncKey is null && incoming.SyncKey is not null ? incoming : current;
        if (keys == current && winner == current) return null;
        return keys with { Participating = winner.Participating, DecisionRevision = winner.DecisionRevision };
    }

    private static void ValidateIdentity(NetworkLinkIdentity? identity)
    {
        var hasSyncKey = identity?.SyncKey is not null;
        if (identity is not { VoteSeed.Length: 32, DecisionRevision: >= 0 } ||
            identity.SyncKey is { Length: not 32 } ||
            hasSyncKey != (identity.Generation != Guid.Empty))
            throw new InvalidDataException("Invalid Network identity.");
    }

    private byte[] SerializeContexts(IReadOnlyList<StoredServerContext> contexts, bool portable = false)
    {
        var normalized = Normalize(contexts);
        ValidateContexts(normalized, requireLocal: !portable);
        _network ??= new NetworkVaultKeys(new NetworkLinkIdentity(RandomNumberGenerator.GetBytes(32)));
        // ZIP carries only the stable voting seed and the decision. A new installation must prove its backup access.
        var keys = portable
            ? new NetworkVaultKeys(_network.Identity with { Generation = Guid.Empty, SyncKey = null })
            : _network;
        return JsonSerializer.SerializeToUtf8Bytes(new ProfileVaultContents(normalized, keys, portable),
            ProfileStoreJsonContext.Default.ProfileVaultContents);
    }
}
