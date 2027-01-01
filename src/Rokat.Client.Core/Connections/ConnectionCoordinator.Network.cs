using System.Security.Cryptography;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Signals that local membership changed after the remote records were checked.</summary>
public sealed class NetworkProjectionConflictException(Exception inner)
    : Exception("The saved servers changed during synchronization.", inner);

/// <summary>Projects verified, portable connections without copying any session or device credentials.</summary>
public sealed partial class ConnectionCoordinator
{
    /// <summary>Rejects conflicting authorities before saving any changes. A local credential is never replaced by a remote one.</summary>
    public static void ValidateNetworkConnections(IReadOnlyList<LinkedProfileCredential> connections,
        IReadOnlyList<StoredServerContext> current, IReadOnlyList<NetworkBookmark>? bookmarks = null,
        ServerTrustPin? explicitlyVerifiedSource = null)
    {
        var ids = new HashSet<Guid>();
        var addresses = new HashSet<Uri>();
        foreach (var link in connections)
        {
            var address = ServerContext.NormalizeAddress(link.ServerAddress);
            if (!ids.Add(link.InstanceId) || !addresses.Add(address) || link.InstanceId == Guid.Empty ||
                link.UserId == Guid.Empty || string.IsNullOrWhiteSpace(link.ProfileSecret) ||
                string.IsNullOrWhiteSpace(link.DisplayName) || link.DisplayName.Length > 128 ||
                !ConnectionLinkParser.IsValidReference(link.FirstConnectionLinkCode))
                throw new InvalidDataException("Invalid Network connection.");
            var pin = ServerTrustPin.Create(address, link.InstanceId, link.ServerIdentityKey);
            RequireLocalOrigin(pin);
            var saved = current.FirstOrDefault(c => c.InstanceId == link.InstanceId);
            if (saved is not null && (saved.ServerIdentityKey != link.ServerIdentityKey ||
                !NetworkBookmark.IsUnjoined(saved) &&
                (saved.UserId != link.UserId || saved.ProfileSecret != link.ProfileSecret ||
                 saved.ProfileIdentityKey != link.ProfileIdentityKey ||
                 saved.FirstConnectionLinkCode != link.FirstConnectionLinkCode)) ||
                current.Any(c => c.InstanceId != link.InstanceId && !c.Hidden && c.ServerAddress == address))
                throw new InvalidDataException("A different local profile was found.");
            if (saved is null || NetworkBookmark.IsUnjoined(saved))
                PasswordCredentialStore.ValidateProfileIdentity(link.ProfileIdentityKey);
        }
        if (bookmarks?.Any(ConflictsWithSavedAddress) == true)
            throw new InvalidDataException("A different server was saved at this address.");
        return;

        void RequireLocalOrigin(ServerTrustPin pin)
        {
            if (ClientApplicationAddressPolicy.IsLanHost(pin.Address) && pin != explicitlyVerifiedSource &&
                !current.Any(saved => saved.ServerAddress == pin.Address && saved.InstanceId == pin.InstanceId &&
                                      saved.ServerIdentityKey == pin.IdentityKey))
                throw new InvalidDataException("A private Network origin must be explicitly selected on this device.");
        }

        bool ConflictsWithSavedAddress(NetworkBookmark bookmark)
        {
            var address = ServerContext.NormalizeAddress(bookmark.ServerAddress);
            var pin = ServerTrustPin.Create(address, bookmark.InstanceId, bookmark.ServerIdentityKey);
            RequireLocalOrigin(pin);
            if (!ConnectionLinkParser.IsValidReference(bookmark.PendingConnectionLinkCode))
                throw new InvalidDataException("Invalid pending connection source.");
            return !ids.Add(bookmark.InstanceId) || !addresses.Add(address) || bookmark.InstanceId == Guid.Empty ||
                   current.Any(c => c.InstanceId == bookmark.InstanceId &&
                                    c.ServerIdentityKey != bookmark.ServerIdentityKey) ||
                   current.Any(c => c.InstanceId != bookmark.InstanceId && !c.Hidden && c.ServerAddress == address);
        }
    }

    /// <summary>Serializes one projection with normal connections, preserving newer local edits and registration secrets.</summary>
    public async Task<IReadOnlyList<StoredServerContext>> ApplyNetworkConnectionsAsync(
        IReadOnlyList<StoredServerContext> captured, IReadOnlyList<LinkedProfileCredential> links,
        IReadOnlySet<Guid> removed, CancellationToken token, IReadOnlyList<NetworkBookmark>? bookmarks = null,
        Func<IReadOnlyList<StoredServerContext>, CancellationToken, Task>? saveCheckpoint = null)
    {
        await _storeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = await LoadNormalizedAsync(token).ConfigureAwait(false);
            try { ValidateNetworkConnections(links, current, bookmarks); }
            catch (InvalidDataException error) { throw new NetworkProjectionConflictException(error); }
            var modified = new List<StoredServerContext>();
            var prior = captured.GroupBy(c => c.InstanceId).ToDictionary(x => x.Key, x => x.First());
            foreach (var bookmark in bookmarks ?? [])
            {
                var index = current.FindIndex(c => c.InstanceId == bookmark.InstanceId);
                if (index < 0)
                {
                    if (prior.ContainsKey(bookmark.InstanceId)) continue;
                    var added = bookmark.CreateLocalEntry();
                    current.Add(added);
                    modified.Add(added);
                    continue;
                }

                var saved = current[index];
                if (!prior.TryGetValue(saved.InstanceId, out var before) || before.Hidden != saved.Hidden ||
                    before.ServerAddress != saved.ServerAddress || before.UserId != saved.UserId ||
                    before.ProfileSecret != saved.ProfileSecret || before.DeviceId != saved.DeviceId) continue;
                if (!NetworkBookmark.IsUnjoined(saved))
                {
                    // A plain bookmark cannot outrank a membership. Reaching this branch requires
                    // a newer deletion followed by an explicit re-add without joining the server.
                    if (saved.Hidden || saved.SetupRequired || saved.UserId == Guid.Empty) continue;
                    current[index] = (bookmark with
                    {
                        ServerAddress = saved.ServerAddress,
                        PendingConnectionLinkCode = saved.ServerAddress == bookmark.ServerAddress
                            ? bookmark.PendingConnectionLinkCode : null
                    }).CreateLocalEntry();
                    modified.Add(current[index]);
                    continue;
                }
                if (before != saved) continue;
                var address = saved.ServerAddress;
                var updated = saved with
                {
                    Hidden = false,
                    ServerName = bookmark.ServerName,
                    DisplayName = bookmark.DisplayName,
                    ServerAddress = address,
                    AutoConnect = false,
                    PendingConnectionLinkCode = saved.ServerAddress == bookmark.ServerAddress
                        ? bookmark.PendingConnectionLinkCode : saved.PendingConnectionLinkCode
                };
                if (updated == saved) continue;
                current[index] = updated;
                modified.Add(updated);
            }
            foreach (var link in links)
            {
                var index = current.FindIndex(c => c.InstanceId == link.InstanceId);
                if (index < 0)
                {
                    if (prior.ContainsKey(link.InstanceId)) continue;
                    var added = new StoredServerContext(ServerContext.NormalizeAddress(link.ServerAddress),
                        link.InstanceId, link.DisplayName, link.ProfileSecret, null, link.UserId, AutoConnect: false,
                        ServerName: link.ServerName, DeviceId: Guid.NewGuid(),
                        DeviceSecret: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                        ProfileIdentityKey: link.ProfileIdentityKey, ServerIdentityKey: link.ServerIdentityKey,
                        FirstConnectionLinkCode: link.FirstConnectionLinkCode);
                    current.Add(added);
                    modified.Add(added);
                    continue;
                }

                var saved = current[index];
                if (!prior.TryGetValue(saved.InstanceId, out var before) || before.Hidden != saved.Hidden ||
                    before.ServerAddress != saved.ServerAddress || before.UserId != saved.UserId) continue;
                if (NetworkBookmark.IsUnjoined(saved))
                {
                    var joined = new ServerContext(saved.ServerAddress, link.InstanceId, link.DisplayName, link.ProfileSecret,
                        userId: link.UserId, autoConnect: false, serverName: link.ServerName,
                        profileIdentityKey: link.ProfileIdentityKey, serverIdentityKey: link.ServerIdentityKey,
                        firstConnectionLinkCode: link.FirstConnectionLinkCode).ToStored();
                    current[index] = joined;
                    modified.Add(joined);
                    continue;
                }
                var updated = saved with
                {
                    ServerName = before.ServerName == saved.ServerName ? link.ServerName : saved.ServerName,
                    DisplayName = before.DisplayName == saved.DisplayName ? link.DisplayName : saved.DisplayName,
                    Hidden = false,
                    ServerAddress = saved.ServerAddress,
                    ServerIdentityKey = link.ServerIdentityKey,
                    Session = saved.Session,
                    AutoConnect = saved.AutoConnect,
                    PendingConnectionLinkCode = saved.PendingConnectionLinkCode
                };
                if (updated == saved) continue;
                current[index] = updated;
                modified.Add(updated);
            }
            for (var index = 0; index < current.Count; index++)
            {
                var saved = current[index];
                if (!removed.Contains(saved.InstanceId) || saved.Hidden ||
                    !prior.TryGetValue(saved.InstanceId, out var before) || before.Hidden ||
                    before.UserId != saved.UserId || before.ServerAddress != saved.ServerAddress) continue;
                current[index] = saved.AsHidden();
                modified.Add(current[index]);
            }
            // Bind only accepted entries. An ignored remote move or a locally removed item cannot add an alias.
            var pins = modified.Where(item => !item.Hidden).Select(item =>
                ServerTrustPin.Create(item.ServerAddress, item.InstanceId, item.ServerIdentityKey)).ToArray();
            if (pins.Length != 0)
            {
                var saved = await credentialStore.LoadTrustPinsAsync(token).ConfigureAwait(false);
                try { foreach (var pin in pins) ServerTrustPin.RequireCompatible(saved, pin); }
                catch (AppApiException error) when (error.ServerCode == "ServerIdentityMismatch")
                {
                    throw new NetworkProjectionConflictException(error);
                }
            }
            if (saveCheckpoint is not null)
            {
                // Nothing is committed until current local credentials have passed validation under
                // the same gate as the write. Once the checkpoint is durable, finish the local commit.
                await saveCheckpoint(modified, token).ConfigureAwait(false);
                token = CancellationToken.None;
            }
            if (modified.Count == 0) return [];
            try { await credentialStore.SaveVerifiedAsync(current, pins, token).ConfigureAwait(false); }
            catch (AppApiException error) when (error.ServerCode == "ServerIdentityMismatch")
            {
                throw new NetworkProjectionConflictException(error);
            }
            RegisterKnownServers(pins);
            foreach (var change in modified)
            {
                foreach (var pair in _runtimeContexts.Where(p => p.Key.InstanceId == change.InstanceId).ToArray())
                {
                    if (!change.Hidden && change.ServerAddress == pair.Key.ServerAddress &&
                        change.UserId == pair.Value.UserId) continue;
                    AdvanceRevision(pair.Key.ServerAddress);
                    pair.Value.SetHidden(change.Hidden);
                    pair.Value.SetAutoConnect(false);
                    pair.Value.Disconnect();
                    ForgetRuntimeContext(pair.Value);
                }
            }
            return modified;
        }
        finally { _storeGate.Release(); }
    }
}
