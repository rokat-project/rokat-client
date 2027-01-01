using System.Security.Cryptography;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Application.Network;

public sealed partial class NetworkSyncService
{
    private sealed record Copy(NetworkSession Session, NetworkReceipt Receipt, NetworkProfileStateDto State)
    {
        public required string IdentityKey { get; init; }
        public Guid Id => Session.InstanceId;
        public bool HasPayload => State is { Deleted: false, UpdatedAt: not null };
        public override string ToString() => nameof(Copy);
    }

    /// <summary>Reads all revisions and merges all reachable copies before attempting a replacement anywhere.</summary>
    private async Task<bool> ProfilesAsync(NetworkJournal journal, IReadOnlyList<StoredServerContext> captured,
        NetworkSession[] active, NetworkSession[] sessions, HashSet<Guid> rotatedMarkers, Guid? target,
        CancellationToken token)
    {
        var devices = NetworkProtection.DevicePublicKey(journal.DevicePrivateKey);
        var pending = new List<Copy>();
        var emptyLocations = new HashSet<Guid>();
        var retry = false;
        var states = await ReadIndependentAsync(sessions, (session, ct) =>
            api.GetNetworkProfileStateAsync(session.Address, session.AccessToken, ct), token).ConfigureAwait(false);
        for (var index = 0; index < sessions.Length; index++)
        {
            var session = sessions[index];
            var receipt = journal.Servers[session.InstanceId];
            if (states[index].Failure is { } failure)
            {
                retry |= Failed(receipt, failure);
                continue;
            }
            try
            {
                var state = states[index].Value ?? throw new InvalidDataException("Missing Network metadata.");
                if (state.Revision < receipt.Revision || state.Revision < 0 ||
                    state.Revision == 0 != (state.Generation == Guid.Empty) ||
                    state.Devices is null || state.Devices.Any(d => d is not { PublicKey.Length: NetworkProtection.RegistrationBytes }) ||
                    state.Devices.DistinctBy(d => d.DeviceId).Count() != state.Devices.Count)
                    throw new InvalidDataException("Invalid Network metadata.");
                var copy = new Copy(session, receipt, state)
                {
                    IdentityKey = captured.First(saved => saved.InstanceId == session.InstanceId &&
                        saved.UserId == session.UserId && saved.DeviceId == session.DeviceId).ProfileIdentityKey!
                };
                if (!copy.HasPayload && (state.Deleted || state.Generation == Guid.Empty ||
                        state.Generation == journal.Generation))
                    emptyLocations.Add(copy.Id);
                if (receipt.PossibleCopy && state.Generation == Guid.Empty)
                {
                    // This installation never wrote here and the server has no generation fence.
                    receipt.PossibleCopy = false;
                    receipt.ResetPending = false;
                    receipt.Generation = Guid.Empty;
                    if (!journal.SyncEnabled) { receipt.State = NetworkCopyState.Paused; continue; }
                }
                if (receipt.DeleteId is not null)
                {
                    await DeleteAsync(copy, token).ConfigureAwait(false);
                    continue;
                }
                if (receipt.ResetPending && state.Generation == journal.Generation)
                {
                    if (!copy.HasPayload) rotatedMarkers.Add(copy.Id);
                    receipt.ResetPending = false;
                    receipt.ConflictingGeneration = null;
                }
                if (state.Deleted && receipt.ResumeRevision != state.Revision)
                {
                    receipt.ResumeRevision = null;
                    Record(receipt, state, null, NetworkCopyState.Deleted);
                    if (!receipt.ResetPending) continue;
                }
                if (receipt.ConflictingGeneration.HasValue)
                {
                    receipt.State = NetworkCopyState.Conflict;
                    continue;
                }
                pending.Add(copy);
            }
            catch (Exception error) when (Recoverable(error, token)) { retry |= Failed(receipt, error); }
        }

        if (pending.Count == 0) return retry;
        var document = new NetworkDocument(journal.Document);
        NetworkLocalProfile? local = null;
        var linkedFirstRead = journal.AwaitingBaseline;
        if (journal.SyncEnabled)
        {
            local = await projection.CaptureAsync(active, token).ConfigureAwait(false);
            try { document.CaptureVaultConnections(captured, journal.Author); }
            catch (NetworkIdentityConflictException)
            {
                // Do not publish disputed authority, but keep participation and withdrawal independent.
                foreach (var copy in pending) copy.Receipt.State = NetworkCopyState.Conflict;
                return false;
            }
            if (!linkedFirstRead) Capture(document, local, journal.Author);
        }

        var ready = new List<Copy>();
        var apply = false;
        foreach (var copy in pending.OrderByDescending(c => c.HasPayload))
        {
            var (session, receipt, state) = copy;
            try
            {
                if (state.Generation != Guid.Empty && state.Generation != journal.Generation &&
                    !journal.Superseded.ContainsKey(state.Generation) && !state.Deleted)
                {
                    var incoming = NetworkGeneration.Epoch(state.Generation);
                    var installed = NetworkGeneration.Epoch(journal.Generation);
                    if (journal.Retired.Contains(state.Generation) && !receipt.ResetPending ||
                        receipt.ResetPending && (receipt.Generation != state.Generation || incoming >= installed) ||
                        incoming == installed && installed > 1)
                    {
                        receipt.ConflictingGeneration = state.Generation;
                        receipt.ResetPending = true;
                        receipt.State = NetworkCopyState.Conflict;
                        continue;
                    }
                    if (state.DeviceEnvelope is not { Length: > 0 } envelope)
                    {
                        if (receipt.ResetPending && !copy.HasPayload)
                        {
                            ready.Add(copy);
                            continue;
                        }
                        // With only an expired marker there is no code to enter. The next fresh copy
                        // includes a new encrypted key for every previously enrolled, active installation.
                        Record(receipt, state, null, copy.HasPayload ? NetworkCopyState.NeedsCode : NetworkCopyState.Pending);
                        continue;
                    }
                    var recovered = NetworkProtection.UnwrapDevice(journal.DevicePrivateKey, copy.Id,
                        session.UserId, state.Generation, session.DeviceId, envelope, copy.IdentityKey);
                    if (receipt.ResetPending && receipt.Generation == state.Generation || incoming < installed)
                    {
                        journal.Superseded[state.Generation] = recovered;
                        journal.Retired.Add(state.Generation);
                        receipt.ResetPending = true;
                        receipt.Generation = state.Generation;
                    }
                    else
                    {
                        if (incoming == installed)
                        {
                            CryptographicOperations.ZeroMemory(recovered);
                            Record(receipt, state, null, NetworkCopyState.NeedsCode);
                            continue;
                        }
                        if (copy.HasPayload)
                        {
                            var check = await ReadPackedAsync(copy, recovered, token).ConfigureAwait(false);
                            try
                            {
                                var verified = NetworkProfileFormat.Unpack(check);
                                EnsureOwner(copy, verified, document);
                            }
                            finally { CryptographicOperations.ZeroMemory(check); }
                        }
                        journal.ReplaceKey(state.Generation, recovered, null);
                        receipt.ResetPending = false;
                    }
                }
                if (copy.HasPayload && journal.SyncEnabled)
                {
                    if (state.Revision != receipt.Revision || receipt.ContentHash is null ||
                        state.Generation != receipt.Generation)
                    {
                        var key = KeyFor(journal, state.Generation);
                        var packed = await ReadPackedAsync(copy, key, token).ConfigureAwait(false);
                        try
                        {
                            var remote = NetworkProfileFormat.Unpack(packed, out var contentHash);
                            EnsureOwner(copy, remote, document);
                            ExcludeReplacedLogins(remote, captured, journal.Author);
                            var merged = document.Merge(remote);
                            ConnectionCoordinator.ValidateNetworkConnections(merged.Connections(), captured, merged.Bookmarks());
                            var remoteDecision = remote.RecommendationDecision();
                            if (!remoteDecision.Participating && remoteDecision.Revision >= journal.Decision &&
                                (journal.Participating || journal.Decision != remoteDecision.Revision))
                                SetDecision(journal, false, remoteDecision.Revision);
                            document = merged;
                            apply = true;
                            Record(receipt, state, contentHash, NetworkCopyState.Pending);
                        }
                        finally { CryptographicOperations.ZeroMemory(packed); }
                    }
                    else
                    {
                        receipt.Available = state.Generation == journal.Generation;
                        receipt.HasCopy = true;
                    }
                }
                if (state.Generation != Guid.Empty && journal.Root is not null && state.Generation != journal.Generation)
                    receipt.ResetPending = true;
                ready.Add(copy);
            }
            catch (Exception error) when (Recoverable(error, token)) { retry |= Failed(receipt, error); }
        }
        if (journal.Root is null)
        {
            if (pending.Any(c => c.State.Generation != Guid.Empty && !c.State.Deleted) ||
                journal.Servers.Values.Any(r => r is { HasCopy: true, Deleted: false }) ||
                ready.Count == 0 || !journal.SyncEnabled) return retry;
            IssueCode(journal);
        }
        if (linkedFirstRead && !apply)
        {
            // An expired last copy leaves a valid generation fence. Only start afresh when every possible
            // location is verifiably empty. A missing, disabled or unreachable location can still hold data.
            if (journal.SyncEnabled && captured.Where(c => c is { Hidden: false, SetupRequired: false } && c.UserId != Guid.Empty &&
                        !string.IsNullOrEmpty(c.ProfileSecret) && !string.IsNullOrEmpty(c.ProfileIdentityKey))
                    .All(c => emptyLocations.Contains(c.InstanceId)))
            {
                journal.AwaitingBaseline = false;
                Capture(document, local!, journal.Author);
            }
            else if (!ready.Any(c => c.Receipt.ResetPending || c.Receipt.ResumeRevision == c.State.Revision))
                return retry;
        }
        if (apply) journal.AwaitingBaseline = false;
        if (journal is { SyncEnabled: true, AwaitingBaseline: false } && local?.ServerCards is { } cards)
        {
            foreach (var session in sessions)
            {
                var id = session.InstanceId;
                if (!cards.TryGetValue(id, out var current) ||
                    !document.Authorities.TryGetValue(id, out var owner) || owner.UserId != session.UserId ||
                    document.Card(id) is not { } saved || !current.CanRestoreFrom(saved) ||
                    journal.Servers[id].Deleted) continue;
                try
                {
                    var revision = await projection.RestoreServerCardAsync(session, current, saved, token)
                        .ConfigureAwait(false);
                    if (revision.HasValue)
                    {
                        if (current.DecorationExpiredVersion is null)
                            document.ConfirmServerRestore(id, revision.Value, journal.Author);
                        document.CaptureCard(id, saved with
                        {
                            DisplayName = current.DecorationExpiredVersion.HasValue ? current.DisplayName : saved.DisplayName,
                            Presence = current.Presence,
                            ProfileVersion = revision.Value
                        }, journal.Author);
                    }
                }
                catch (Exception error) when (Recoverable(error, token))
                {
                    // This copy remains intact. A failed verification must not turn a stale server into a new edit.
                }
            }
        }
        ExcludeReplacedLogins(document, captured, journal.Author);
        if (journal.SyncEnabled) document.RememberDecision(journal.Participating, journal.Decision, journal.Author);
        // An idle poll only needs the digest. A merge can change fields without advancing the maximum clock.
        var savedDigest = _store.SavedDigest(journal.Document);
        var unchangedDocument = !apply && document.Clock == journal.Document.Clock && savedDigest is not null &&
            ready.All(copy => copy.HasPayload && savedDigest.AsSpan().SequenceEqual(copy.Receipt.ContentHash));
        if (unchangedDocument) document = journal.Document;
        PackedNetworkProfile? packedDocument;
        try { packedDocument = unchangedDocument ? null : NetworkProfileFormat.PackSnapshot(document); }
        catch (InvalidDataException)
        {
            // Legitimate original images from several servers can exceed the aggregate payload limit.
            // Keep the last good journal and allow withdrawal and rotation of the existing bytes.
            journal.AwaitingBaseline = linkedFirstRead;
            foreach (var copy in ready)
            {
                var receipt = copy.Receipt;
                receipt.ContentHash = null;
                receipt.State = NetworkCopyState.Failed;
                if (!receipt.ResetPending || copy.State.Generation == Guid.Empty ||
                    copy.State.Generation == journal.Generation) continue;
                try
                {
                    if (!copy.HasPayload) rotatedMarkers.Add(copy.Id);
                    await RotateAsync(journal, copy, devices, token).ConfigureAwait(false);
                    receipt.ContentHash = null;
                    if (copy.HasPayload) receipt.State = NetworkCopyState.Failed;
                }
                catch (Exception error) when (Recoverable(error, token)) { retry |= Failed(receipt, error); }
            }
            return retry;
        }
        try
        {
            var digest = packedDocument?.ContentHash ?? savedDigest!;
            var previous = journal.Document;
            journal.Document = document;
            journal.ApplyPending = apply;
            if (apply)
            {
                if (!await ProjectAsync(journal, captured, local, token, packedDocument).ConfigureAwait(false))
                {
                    journal.Document = previous;
                    journal.ApplyPending = false;
                    journal.AwaitingBaseline = linkedFirstRead;
                    foreach (var copy in ready) copy.Receipt.ContentHash = null;
                    return false;
                }
            }
            else await _store.SaveAsync(journal, token, packedDocument).ConfigureAwait(false);

            foreach (var copy in ready)
            {
                var (session, receipt, state) = copy;
                if (target.HasValue && target != copy.Id && !receipt.ResetPending)
                {
                    if (copy.HasPayload && digest.AsSpan().SequenceEqual(receipt.ContentHash))
                        Record(receipt, state, digest, NetworkCopyState.Current);
                    continue;
                }
                if (!document.Authorities.ContainsKey(copy.Id) && journal.SyncEnabled) continue;
                try
                {
                    if (state.Deleted && receipt.ResumeRevision == state.Revision && journal.SyncEnabled)
                    {
                        await ReplaceAsync(journal, copy, devices, packedDocument?.Bytes, digest,
                            rotate: state.Generation != journal.Generation, enroll: true, token).ConfigureAwait(false);
                        continue;
                    }
                    if (state.Generation != Guid.Empty && state.Generation != journal.Generation)
                    {
                        if (!receipt.ResetPending && !state.Deleted)
                            throw new NetworkIdentityConflictException();
                        // A retry for an unrelated copy must never turn this reset into a fresh upload.
                        if (!copy.HasPayload) rotatedMarkers.Add(copy.Id);
                        await RotateAsync(journal, copy, devices, token).ConfigureAwait(false);
                        if (copy.HasPayload && journal.SyncEnabled && !digest.AsSpan().SequenceEqual(receipt.ContentHash))
                            retry = true;
                        continue;
                    }
                    if (!journal.SyncEnabled || journal.AwaitingBaseline ||
                        !copy.HasPayload && rotatedMarkers.Contains(copy.Id)) continue;
                    var enrolled = state.Devices.Any(d => d.DeviceId == session.DeviceId &&
                        devices.AsSpan().SequenceEqual(NetworkProtection.VerifyRegistration(copy.Id,
                            session.UserId, d, copy.IdentityKey)));
                    var unchanged = copy.HasPayload && digest.AsSpan().SequenceEqual(receipt.ContentHash);
                    if (unchanged && enrolled)
                    {
                        Record(receipt, state, digest, NetworkCopyState.Current);
                        continue;
                    }
                    if (state.Deleted && receipt.ResumeRevision != state.Revision) continue;
                    await ReplaceAsync(journal, copy, devices, unchanged ? null : packedDocument?.Bytes, digest,
                        rotate: false, enroll: !enrolled, token).ConfigureAwait(false);
                }
                catch (Exception error) when (Recoverable(error, token)) { retry |= Failed(receipt, error); }
            }
        }
        finally { if (packedDocument is not null) CryptographicOperations.ZeroMemory(packedDocument.Bytes); }
        return retry;
    }

    private static void Capture(NetworkDocument document, NetworkLocalProfile local, Guid author)
    {
        if (local.Card is not null) document.CaptureCard(null, local.Card, author);
        if (local.Appearance is not null) document.CaptureAppearance(local.Appearance, author);
        if (local.ServerCards is not null)
            foreach (var (id, card) in local.ServerCards)
                if (document.Authorities.ContainsKey(id)) document.CaptureCard(id, card, author);
        if (local.Registrations is null) return;

        foreach (var (id, devices) in local.Registrations)
            if (document.Authorities.ContainsKey(id)) document.CaptureDevices(id, devices, author);
    }

    private static void EnsureOwner(Copy copy, NetworkDocument remote, NetworkDocument local)
    {
        if (!remote.Authorities.TryGetValue(copy.Id, out var owner) || owner.UserId != copy.Session.UserId ||
            local.Authorities.TryGetValue(copy.Id, out var saved) && owner != saved ||
            !CryptographicOperations.FixedTimeEquals(remote.VoteSeed, local.VoteSeed))
            throw new NetworkIdentityConflictException();
    }

    private static byte[] KeyFor(NetworkJournal journal, Guid generation) =>
        (journal.Generation == generation ? journal.Root : journal.Superseded.GetValueOrDefault(generation))
        ?? throw new NetworkIdentityConflictException();

    private async Task<byte[]> ReadPackedAsync(Copy copy, byte[] key, CancellationToken token)
    {
        var response = await api.GetNetworkProfileAsync(copy.Session.Address, copy.Session.AccessToken, token)
            .ConfigureAwait(false);
        if (response.UserId != copy.Session.UserId) throw new NetworkIdentityConflictException();
        if (response.Revision != copy.State.Revision || response.Generation != copy.State.Generation)
            throw new AppApiException(AppApiError.RequestFailed, "NetworkConflict", statusCode: 409);
        return NetworkProtection.OpenCopy(key, copy.Id, response);
    }

    private static bool Failed(NetworkReceipt receipt, Exception error)
    {
        receipt.State = error switch
        {
            AppApiException { StatusCode: 507 } or AppApiException { ServerCode: "NetworkQuotaExceeded" or "StorageDiskLow" }
                => NetworkCopyState.QuotaExceeded,
            AppApiException { StatusCode: 409 } or AppApiException { ServerCode: "NetworkConflict" }
                or NetworkIdentityConflictException => NetworkCopyState.Conflict,
            AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } or
                OperationCanceledException or TimeoutException or HttpRequestException => NetworkCopyState.Unknown,
            _ => NetworkCopyState.Failed
        };
        return error is AppApiException { StatusCode: 409 } or AppApiException { ServerCode: "NetworkConflict" };
    }

    private static void Record(NetworkReceipt receipt, NetworkProfileStateDto state, byte[]? digest,
        NetworkCopyState result)
    {
        receipt.Revision = state.Revision;
        receipt.PossibleCopy = false;
        receipt.Generation = state.Generation;
        receipt.Deleted = state.Deleted;
        receipt.State = result;
        receipt.HasCopy = state is { Deleted: false, UpdatedAt: not null };
        receipt.LastSuccess = state.UpdatedAt ?? receipt.LastSuccess;
        receipt.ContentHash = digest;
        receipt.Available = receipt is { HasCopy: true, ResetPending: false } &&
            result is NetworkCopyState.Current or NetworkCopyState.Pending;
        receipt.WriteId = null;
        receipt.WriteDigest = null;
    }
}
