using System.Security.Cryptography;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Application.Network;

/// <summary>Validates the snapshot using only the address explicitly supplied on the welcome screen.</summary>
public sealed class NetworkRecoveryService(IAppApi server, INetworkApi network, IServerTrustStore trust)
{
    public async Task<NetworkRestorePlan> PrepareAsync(Uri address, string code, CancellationToken token = default)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address))
            throw new AppApiException(AppApiError.RequestFailed, "NetworkUnavailable");
        var normalized = ServerContext.NormalizeAddress(address);
        var root = NetworkRecoveryCode.DeriveSyncKey(code);
        try
        {
            var pins = await trust.LoadTrustPinsAsync(token).ConfigureAwait(false);
            if (server is IServerTrustReceiver receiver)
                foreach (var pin in pins)
                {
                    if (!pin.Retired) receiver.Trust(pin.Address, pin.InstanceId, pin.IdentityKey);
                    else if (server is IServerTrustTransitionReceiver transition)
                        transition.TrustHistoricalIdentity(pin.Address, pin.InstanceId, pin.IdentityKey);
                }
            var info = await server.GetServerInfoAsync(normalized, token).ConfigureAwait(false);
            if (info.InstanceId == Guid.Empty || info.ProtocolVersion != ProtocolConstants.ApiVersion || info.SetupRequired ||
                info.Network is not { Enabled: true, Profiles: true })
                throw new AppApiException(AppApiError.RequestFailed, "NetworkUnavailable");
            var sourcePin = ServerTrustPin.Create(normalized, info.InstanceId, info.IdentityKey);
            ServerTrustPin.RequireCompatible(pins, sourcePin);
            if (!pins.Any(pin => pin.InstanceId == info.InstanceId))
            {
                await trust.SaveTrustPinsAsync([sourcePin], token).ConfigureAwait(false);
                (server as IServerTrustReceiver)?.Trust(sourcePin.Address, sourcePin.InstanceId, sourcePin.IdentityKey);
            }
            using var attempt = (server as IServerTrustReceiver)?.BeginAttempt(
                sourcePin.Address, sourcePin.InstanceId, sourcePin.IdentityKey);
            var snapshot = await (attempt?.Network ?? network).RecoverNetworkProfileForInstanceAsync(normalized,
                info.InstanceId, NetworkProtection.Access(root, info.InstanceId), token).ConfigureAwait(false);
            var packed = NetworkProtection.OpenCopy(root, info.InstanceId, snapshot);
            try
            {
                var document = NetworkProfileFormat.Unpack(packed, out var contentHash);
                var source = document.Connections().SingleOrDefault(link => link.InstanceId == info.InstanceId);
                if (source is null || source.ServerIdentityKey != info.IdentityKey)
                    throw new NetworkIdentityConflictException();
                var connections = document.Connections();
                ConnectionCoordinator.ValidateNetworkConnections(connections, [], document.Bookmarks(), sourcePin);
                if (snapshot.Revision <= 0 ||
                    !document.Authorities.TryGetValue(info.InstanceId, out var owner) || owner.UserId != snapshot.UserId)
                    throw new NetworkIdentityConflictException();
                var imported = connections.Select(item => ServerTrustPin.Create(item.ServerAddress, item.InstanceId,
                        item.ServerIdentityKey))
                    .Concat(document.Bookmarks().Select(item => ServerTrustPin.Create(item.ServerAddress, item.InstanceId,
                        item.ServerIdentityKey)));
                foreach (var pin in imported) ServerTrustPin.RequireCompatible(pins, pin);
                return new NetworkRestorePlan(normalized, info, snapshot, document, contentHash,
                    [.. root], code.Trim());
            }
            finally { CryptographicOperations.ZeroMemory(packed); }
        }
        finally { CryptographicOperations.ZeroMemory(root); }
    }
}

/// <summary>Holds an authenticated import in memory. Previewing it never touches the current vault.</summary>
public sealed class NetworkRestorePlan : IDisposable
{
    private readonly byte[] _root;
    private readonly string _code;
    private readonly byte[] _digest;
    private readonly Uri _address;
    private readonly ServerInfoResponse _info;
    private readonly Guid _generation;
    private readonly long _revision;
    private bool _disposed;

    internal NetworkRestorePlan(Uri address, ServerInfoResponse info, NetworkProfileDto snapshot,
        NetworkDocument document, byte[] digest, byte[] root, string code)
    {
        _address = address;
        _info = info;
        _generation = snapshot.Generation;
        _revision = snapshot.Revision;
        _digest = digest;
        _root = root;
        _code = code;
        Document = document;
        UpdatedAt = snapshot.UpdatedAt;
    }

    private NetworkDocument Document { get; }
    public string SourceAddress => _address.ToString();

    /// <summary>Uses the selected origin for this login attempt only. A successful connection commits a move.</summary>
    public StoredServerContext LoginTarget(StoredServerContext profile) =>
        profile.InstanceId == _info.InstanceId ? profile with { ServerAddress = _address } : profile;
    public DateTimeOffset UpdatedAt { get; }
    public int ConnectionCount => Document.Authorities.Count + Document.Bookmarks().Count;
    public string Name => Document.Card(null)?.DisplayName ?? Document.Connections()
        .Single(x => x.InstanceId == _info.InstanceId).DisplayName;
    public NetworkProfileCard? LocalCard => Document.Card(null);
    public NetworkAppearance? Appearance => Document.Appearance();

    public async Task<IReadOnlyList<StoredServerContext>> ImportAsync(PasswordCredentialStore vault,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!vault.Exists)
            return await vault.CreateNetworkProfileAsync(StageAsync, token).ConfigureAwait(false);

        // A retry is allowed only for a matching identity with exactly the same registrations.
        var existing = await vault.LoadAsync(token).ConfigureAwait(false);
        var links = Document.Connections();
        ConnectionCoordinator.ValidateNetworkConnections(links, existing, Document.Bookmarks());
        if (existing.Count == 0 || links.Any(link => !existing.Any(saved => saved.InstanceId == link.InstanceId &&
                saved.ServerAddress == link.ServerAddress && saved.UserId == link.UserId && !saved.Hidden)))
            throw new NetworkIdentityConflictException();
        var identity = await vault.ReadNetworkIdentityAsync(token).ConfigureAwait(false);
        if (identity is null || !CryptographicOperations.FixedTimeEquals(identity.VoteSeed, Document.VoteSeed) ||
            identity.Generation != _generation)
            throw new NetworkIdentityConflictException();
        var pins = await vault.LoadTrustPinsAsync(token).ConfigureAwait(false);
        if (existing.Any(item =>
            {
                var pin = ServerTrustPin.Create(item.ServerAddress, item.InstanceId, item.ServerIdentityKey);
                return !pins.Contains(pin) &&
                       !(item.Hidden && item.Session is null && !item.AutoConnect &&
                         pins.Contains(pin with { Retired = true }));
            })) throw new NetworkIdentityConflictException();
        return (StoredServerContext[])[.. existing.Where(saved => links.Any(link => saved.InstanceId == link.InstanceId))];
    }

    private async Task<IReadOnlyList<StoredServerContext>> StageAsync(PasswordCredentialStore staged,
        CancellationToken token)
    {
        var profiles = Document.Connections().ToArray();
        var decision = Document.RecommendationDecision();
        profiles[0] = profiles[0] with
        {
            Network = new NetworkLinkIdentity(Document.VoteSeed, _generation, _root, decision.Participating, decision.Revision)
        };
        var imported = await staged.ImportLinkedProfilesAsync(profiles, token).ConfigureAwait(false);
        // The welcome screen connects only memberships returned by this method. Unjoined servers
        // enter the staged vault without an invitation, a session or an automatic login.
        var bookmarks = Document.Bookmarks();
        if (bookmarks.Count != 0)
            await staged.SaveAsync([.. imported, .. bookmarks.Select(item => item.CreateLocalEntry())], token)
                .ConfigureAwait(false);
        using var store = new NetworkJournalStore(staged);
        var journal = await store.OpenAsync(token).ConfigureAwait(false);
        try
        {
            journal.Document = Document;
            journal.AwaitingBaseline = false;
            journal.RecoveryCode = _code;
            journal.CodeOffered = true;
            journal.ApplyPending = true;
            foreach (var profile in profiles)
                journal.Servers[profile.InstanceId] = new NetworkReceipt
                {
                    Name = profile.ServerName ?? profile.ServerAddress.Host,
                    Address = profile.ServerAddress,
                    UserId = profile.UserId,
                    Generation = _generation,
                    PossibleCopy = true
                };
            journal.Servers[_info.InstanceId] = new NetworkReceipt
            {
                Name = _info.Name,
                Address = _address,
                UserId = Document.Authorities[_info.InstanceId].UserId,
                ProfilesEnabled = true,
                RetentionDays = _info.Network!.RetentionDays,
                LastSuccess = UpdatedAt,
                HasCopy = true,
                Generation = _generation,
                Revision = _revision,
                ContentHash = _digest
            };
            await store.SaveAsync(journal, token).ConfigureAwait(false);
        }
        finally { journal.Clear(); }
        return imported;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_root);
    }

    public override string ToString() => nameof(NetworkRestorePlan);
}
