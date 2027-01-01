using System.Security.Cryptography;

namespace Rokat.Client.Application.Network;

public sealed partial class NetworkSyncService
{
    private async Task DeleteAsync(Copy copy, CancellationToken token)
    {
        var (session, receipt, state) = copy;
        if (!state.Deleted)
        {
            if (state.Revision != receipt.DeleteRevision || state.Generation != receipt.Generation)
            {
                receipt.DeleteId = null;
                receipt.DeleteRevision = null;
                throw new NetworkIdentityConflictException();
            }
            var request = new NetworkDeleteProfileRequest(receipt.DeleteId!.Value, state.Revision, state.Generation);
            state = await api.DeleteNetworkProfileAsync(session.Address, session.AccessToken, request, token)
                .ConfigureAwait(false);
            if (!state.Deleted || state.LastRequestId != request.RequestId) throw new InvalidDataException();
        }
        receipt.DeleteId = null;
        receipt.DeleteRevision = null;
        receipt.ResumeRevision = null;
        Record(receipt, state, null, NetworkCopyState.Deleted);
    }

    /// <summary>Re-encrypts the exact earlier bytes, so key replacement cannot enlarge a full backup.</summary>
    private async Task RotateAsync(NetworkJournal journal, Copy copy, byte[] publicKey, CancellationToken token)
    {
        byte[]? content = null;
        byte[]? contentHash = null;
        try
        {
            if (copy.HasPayload)
            {
                var old = KeyFor(journal, copy.State.Generation);
                content = await ReadPackedAsync(copy, old, token).ConfigureAwait(false);
                EnsureOwner(copy, NetworkProfileFormat.Unpack(content, out contentHash), journal.Document);
            }
            // Enrollment is a separate, optional growth operation. Rotation itself must fit a full quota.
            await ReplaceAsync(journal, copy, publicKey, content, contentHash,
                rotate: true, enroll: false, token).ConfigureAwait(false);
        }
        finally
        {
            if (content is not null) CryptographicOperations.ZeroMemory(content);
        }
    }

    private async Task ReplaceAsync(NetworkJournal journal, Copy copy, byte[] publicKey,
        byte[]? content, byte[]? digest, bool rotate, bool enroll, CancellationToken token)
    {
        var (session, receipt, state) = copy;
        var root = journal.Root ?? throw new InvalidOperationException();
        var generation = journal.Generation;
        var access = NetworkProtection.Access(root, copy.Id);
        var keys = new Dictionary<Guid, NetworkDeviceKeyDto>();
        if ((rotate || !copy.HasPayload) && content is not null)
            foreach (var device in state.Devices) keys.Add(device.DeviceId, device);
        var registration = enroll ? NetworkProtection.RegisterDevice(publicKey, copy.Id, session.UserId,
            session.DeviceId, copy.IdentityKey) : null;
        if (registration is not null) keys[session.DeviceId] = new NetworkDeviceKeyDto(session.DeviceId, registration);
        var envelopes = keys.Values.Select(d => NetworkProtection.WrapDevice(root, copy.Id, session.UserId,
            generation, d, copy.IdentityKey)).ToArray();
        var payload = content is null ? null :
            NetworkProtection.SealCopy(root, copy.Id, session.UserId, generation, content);
        var intent = SHA256.HashData([.. generation.ToByteArray(), .. BitConverter.GetBytes(state.Revision),
            .. digest ?? [], (byte)(rotate ? 1 : 0), (byte)(enroll ? 1 : 0)]);
        if (receipt.WriteId is null || !intent.AsSpan().SequenceEqual(receipt.WriteDigest))
        {
            receipt.WriteDigest = intent;
            receipt.WriteId = Guid.NewGuid();
        }
        var request = new NetworkWriteProfileRequest(receipt.WriteId.Value, state.Revision, state.Generation,
            generation, access.Locator, access.Proof, payload, receipt.ResumeRevision == state.Revision,
            registration, envelopes.Length == 0 ? null : envelopes);
        var result = await api.WriteNetworkProfileAsync(session.Address, session.AccessToken, request, token)
            .ConfigureAwait(false);
        if (result.Generation != generation || result.Revision <= state.Revision ||
            result.LastRequestId != request.RequestId || (digest is not null && (result.Deleted || result.UpdatedAt is null)))
            throw new InvalidDataException("Unconfirmed Network write.");
        receipt.ResetPending = false;
        receipt.ResumeRevision = null;
        receipt.ConflictingGeneration = null;
        Record(receipt, result, digest, result.Deleted ? NetworkCopyState.Deleted :
            result.UpdatedAt.HasValue ? NetworkCopyState.Current : NetworkCopyState.Pending);
    }

    private async Task UnlockAsync(NetworkJournal journal, NetworkSession session, string code, CancellationToken token)
    {
        var root = NetworkRecoveryCode.DeriveSyncKey(code);
        byte[]? packed = null;
        try
        {
            var response = await api.RecoverNetworkProfileForInstanceAsync(session.Address, session.InstanceId,
                NetworkProtection.Access(root, session.InstanceId), token).ConfigureAwait(false);
            var receipt = journal.Servers[session.InstanceId];
            var finishReset = receipt.ResetPending && receipt.Generation == response.Generation && journal.Root is not null;
            if (response.UserId != session.UserId || response.Revision < receipt.Revision ||
                !finishReset && journal.Retired.Contains(response.Generation))
                throw new NetworkIdentityConflictException();
            packed = NetworkProtection.OpenCopy(root, session.InstanceId, response);
            var profile = NetworkProfileFormat.Unpack(packed);
            if (!profile.Authorities.TryGetValue(session.InstanceId, out var owner) || owner.UserId != session.UserId)
                throw new NetworkIdentityConflictException();
            var saved = await vault.LoadAsync(token).ConfigureAwait(false);
            ExcludeReplacedLogins(profile, saved, journal.Author);
            Core.Connections.ConnectionCoordinator.ValidateNetworkConnections(profile.Connections(), saved,
                profile.Bookmarks());
            if (journal.Root is not null && journal.Generation != response.Generation)
            {
                if (receipt.Generation != response.Generation ||
                    !finishReset && (receipt.ConflictingGeneration.HasValue || journal.Retired.Contains(response.Generation)) ||
                    !CryptographicOperations.FixedTimeEquals(profile.VoteSeed, journal.Document.VoteSeed))
                    throw new NetworkIdentityConflictException();
                var incoming = NetworkGeneration.Epoch(response.Generation);
                var installed = NetworkGeneration.Epoch(journal.Generation);
                switch (incoming.CompareTo(installed))
                {
                    case > 0 when !finishReset:
                        // This installation missed a rotation and lacks its own envelope. The verified newer
                        // generation becomes authoritative, even if the device still knows its old code.
                        journal.ReplaceKey(response.Generation, [.. root], code.Trim());
                        journal.CodeOffered = true;
                        return;
                    case 0 when !finishReset && installed == 1:
                        // Two independent first copies can be joined after a ZIP import. Fence both old
                        // generation IDs while retaining the code that the user saved on this installation.
                        var offered = journal.CodeOffered;
                        var prompted = journal.CodePrompted;
                        journal.ReplaceKey(NetworkGeneration.Next(installed), [.. journal.Root], journal.RecoveryCode);
                        journal.CodeOffered = offered;
                        journal.CodePrompted = prompted;
                        break;
                    case >= 0:
                        throw new NetworkIdentityConflictException();
                }
                journal.Superseded[response.Generation] = [.. root];
                journal.Retired.Add(response.Generation);
                foreach (var other in journal.Servers.Values.Where(item => item.Generation == response.Generation))
                {
                    other.ResetPending = true;
                    other.Available = false;
                    other.ContentHash = null;
                }
                return;
            }
            if (journal.Root is null)
            {
                // A pre-Network installation has a locally generated seed but no established backup authority.
                // Only a valid code and the very same local community credentials can replace that seed.
                journal.Document = new NetworkDocument(journal.Document, profile.VoteSeed);
                journal.AwaitingBaseline = true;
            }
            else if (!CryptographicOperations.FixedTimeEquals(profile.VoteSeed, journal.Document.VoteSeed))
                throw new NetworkIdentityConflictException();
            journal.ReplaceKey(response.Generation, [.. root], code.Trim());
            journal.CodeOffered = true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root);
            if (packed is not null) CryptographicOperations.ZeroMemory(packed);
        }
    }
}
