using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Application.Network;

/// <summary>A session for which the normal login flow has verified the server instance and local account.</summary>
public sealed record NetworkSession(Uri Address, Guid UserId, Guid DeviceId, string AccessToken, ServerInfoResponse Info)
{
    public Guid InstanceId => Info.InstanceId;
    public override string ToString() => nameof(NetworkSession);
}

public sealed record NetworkLocalProfile(NetworkProfileCard? Card, NetworkAppearance? Appearance,
    IReadOnlyDictionary<Guid, NetworkProfileCard>? ServerCards = null,
    IReadOnlyDictionary<Guid, IReadOnlyList<DeviceDto>>? Registrations = null);

/// <summary>Exposes only portable settings and the public profile to the synchronization engine.</summary>
public interface INetworkProjection
{
    Task<NetworkLocalProfile> CaptureAsync(IReadOnlyList<NetworkSession> sessions, CancellationToken token);

    Task ApplyAsync(NetworkDocument document, NetworkLocalProfile? before,
        IReadOnlyList<StoredServerContext> changed, CancellationToken token);

    /// <summary>Returns the newly verified revision only when a server's own older card has been reconciled.</summary>
    Task<long?> RestoreServerCardAsync(NetworkSession session, NetworkProfileCard current,
        NetworkProfileCard saved, CancellationToken token) => Task.FromResult<long?>(null);
}

/// <summary>Reconciles independent copies on the client. A failed location cannot acknowledge work for another one.</summary>
public sealed partial class NetworkSyncService(PasswordCredentialStore vault, INetworkApi api,
    ConnectionCoordinator coordinator, INetworkProjection projection) : IAsyncDisposable
{
    private readonly NetworkJournalStore _store = new(vault);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NetworkJournal? _journal;
    private readonly HashSet<Guid> _newlyEnabled = [];
    private bool _disposed;
    private long _replacementRevision = -1;

    public bool HasPendingReplacements => _replacementRevision != vault.ReplacementRevision;
    public IReadOnlyList<(ServerTrustPin Pin, Guid UserId)> ReplacedServers { get; private set; } = [];

    public NetworkStatus Status { get; private set; } = NetworkStatus.Initial;
    public IReadOnlyList<NetworkRegistration> Registrations { get; private set; } = [];
    public ReadOnlyMemory<byte> VoteSeed => _journal?.Document.VoteSeed ?? ReadOnlyMemory<byte>.Empty;
    public bool ShouldOfferCode { get; private set; }
    public event Action<NetworkCopyStatus>? ProfilesEnabled;

    /// <summary>Reads or edits participation before the desktop session starts, without contacting any community.</summary>
    public static async Task<(bool SyncEnabled, bool Participating)> StartupChoicesAsync(
        PasswordCredentialStore profile, bool? sync, bool? participate, CancellationToken token)
    {
        using var store = new NetworkJournalStore(profile);
        var journal = await store.OpenAsync(token).ConfigureAwait(false);
        try
        {
            if (sync is { } enabled) journal.SyncEnabled = enabled;
            if (participate is { } choice && journal.Participating != choice)
            {
                journal.ExplicitWithdrawal = !choice;
                SetDecision(journal, choice, checked(journal.Decision + 1));
            }
            if (sync.HasValue || participate.HasValue) await store.SaveAsync(journal, token).ConfigureAwait(false);
            return (journal.SyncEnabled, journal.Participating);
        }
        finally { journal.Clear(); }
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var journal = _journal ??= await _store.OpenAsync(token).ConfigureAwait(false);
            await ForgetReplacedServersAsync(journal, token).ConfigureAwait(false);
            if (journal.ApplyPending)
                await ProjectAsync(journal, await vault.LoadAsync(token).ConfigureAwait(false), null, token)
                    .ConfigureAwait(false);
            await _store.SaveAsync(journal, token).ConfigureAwait(false);
            Publish(journal);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Retires only locally confirmed replacements. No request is sent to the new owner of the address.</summary>
    private async Task ForgetReplacedServersAsync(NetworkJournal journal, CancellationToken token)
    {
        var revision = vault.ReplacementRevision;
        if (_replacementRevision == revision) return;
        var replaced = await coordinator.ForgetReplacedProfilesAsync(token).ConfigureAwait(false);
        var locations = new List<(ServerTrustPin Pin, Guid UserId)>(replaced.Count);
        foreach (var (pin, previousUserId) in replaced)
        {
            journal.Servers.Remove(pin.InstanceId, out var receipt);
            var userId = receipt?.UserId ?? journal.Document.Authorities.GetValueOrDefault(pin.InstanceId)?.UserId;
            locations.Add((pin, userId ?? previousUserId));
            journal.PendingConnections?.Remove(pin.InstanceId);
            journal.Document.ForgetReplacedServer(pin, journal.Author);
            _newlyEnabled.Remove(pin.InstanceId);
        }
        if (replaced.Count > 0)
        {
            journal.ForgetUnusedKeys();
            await _store.SaveAsync(journal, token).ConfigureAwait(false);
        }
        ReplacedServers = locations;
        _replacementRevision = revision;
    }

    // An offline peer may have re-added the retired instance at a different address. Only a new
    // local registration can make that instance eligible for synchronization again.
    private void ExcludeReplacedLogins(NetworkDocument document, IReadOnlyList<StoredServerContext> saved, Guid author)
    {
        foreach (var (pin, _) in ReplacedServers)
            if (!saved.Any(context => context.InstanceId == pin.InstanceId))
                document.ForgetReplacedServer(pin, author);
    }

    /// <summary>Reads the code only on its issuing or restoring device. It is never included in status events.</summary>
    public async Task<string?> GetCodeAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed || !vault.Exists) return null;
            var journal = _journal ??= await _store.OpenAsync(token).ConfigureAwait(false);
            return journal.RecoveryCode;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Dismisses the reminder only after the current code reached the visible profile synchronization settings.</summary>
    public async Task MarkCodeShownAsync(string code, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed || _journal is not { CodeOffered: false } journal || journal.RecoveryCode != code) return;
            journal.CodeOffered = true;
            try { await _store.SaveAsync(journal, token).ConfigureAwait(false); }
            catch
            {
                journal.CodeOffered = false;
                throw;
            }
            ShouldOfferCode = false;
            Status = Status with { CodeReminder = false };
        }
        finally { _gate.Release(); }
    }

    public Task SynchronizeAsync(IReadOnlyList<NetworkSession> sessions, CancellationToken token = default) =>
        RunAsync(sessions, null, null, null, token);

    public Task ExecuteAsync(NetworkAction action, IReadOnlyList<NetworkSession> sessions,
        Guid? instanceId = null, string? code = null, CancellationToken token = default) =>
        RunAsync(sessions, action, instanceId, code, token);

    public IReadOnlyList<NetworkDiscoverySource> Sources(IReadOnlyList<NetworkSession> sessions) =>
        (NetworkDiscoverySource[])[.. sessions.Where(session => session.Info is { SetupRequired: false, Network: { Enabled: true, Recommendations: true } })
            .Select(session => new NetworkDiscoverySource(session.Info.Name, (cursor, ct) =>
                api.GetNetworkRecommendationsAsync(session.Address, session.AccessToken, cursor, ct)))];

    private async Task RunAsync(IReadOnlyList<NetworkSession> sessions, NetworkAction? action, Guid? instanceId,
        string? code, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var journal = _journal ??= await _store.OpenAsync(token).ConfigureAwait(false);
            await ForgetReplacedServersAsync(journal, token).ConfigureAwait(false);
            var captured = await _store.ReadSnapshotAsync(journal, token).ConfigureAwait(false);
            if (journal.ApplyPending)
            {
                await ProjectAsync(journal, captured, null, token).ConfigureAwait(false);
                captured = await vault.LoadAsync(token).ConfigureAwait(false);
            }
            var active = Observe(journal, sessions, captured);
            var withdrawing = action == NetworkAction.DisableRecommendations || journal.ExplicitWithdrawal;
            if (withdrawing || journal.AwaitingBaseline || action == NetworkAction.ResetCode)
                RememberUnverifiedLocations(journal, captured, withdrawing, action == NetworkAction.ResetCode);
            if (action.HasValue)
            {
                await ApplyActionAsync(journal, active, action.Value, instanceId, code, token).ConfigureAwait(false);
                await _store.SaveAsync(journal, token).ConfigureAwait(false);
            }

            var target = action == NetworkAction.Retry ? instanceId : null;
            var sources = active.Where(s => s.Info.Network is { Enabled: true, Recommendations: true }).ToArray();
            var decisions = await ReadDecisionsAsync(journal, sources, token).ConfigureAwait(false);

            var copies = active.Where(s => s.Info.Network is { Enabled: true, Profiles: true } &&
                (journal.SyncEnabled || journal.Servers[s.InstanceId] is { ResetPending: true } or { DeleteId: not null }))
                .ToArray();
            if (journal.ApplyPending)
            {
                // A local identity conflict must not lock the user out of participation controls.
                foreach (var copy in copies) journal.Servers[copy.InstanceId].State = NetworkCopyState.Conflict;
            }
            else if (copies.Length > 0)
            {
                var rotatedMarkers = new HashSet<Guid>();
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (!await ProfilesAsync(journal, captured, active, copies, rotatedMarkers, target, token)
                            .ConfigureAwait(false)) break;
                    var refreshed = await vault.LoadAsync(token).ConfigureAwait(false);
                    captured = refreshed;
                    copies = [.. copies.Where(s => Matches(s, refreshed))];
                    if (copies.Length == 0) break;
                }
            }
            if (sources.Length > 0)
            {
                // A different server's encrypted copy may be carrying an opt-out or a removed connection.
                // Recheck local membership after projection, without querying any discovery feed.
                if (copies.Length > 0)
                {
                    captured = await vault.LoadAsync(token).ConfigureAwait(false);
                    active = [.. active.Where(s => Matches(s, captured))];
                    sources = [.. sources.Where(active.Contains)];
                    foreach (var removed in decisions.Keys.Except(sources).ToArray()) decisions.Remove(removed);
                }
                await ContributionsAsync(journal, active, sources, decisions, target, token).ConfigureAwait(false);
            }
            journal.ForgetUnusedKeys();
            // A generated key alone cannot restore anything. Offer it once a server confirms a copy.
            var offerCode = journal is { CodePrompted: false, CodeOffered: false, RecoveryCode: not null } &&
                journal.Servers.Values.Any(copy => copy is { State: NetworkCopyState.Current, HasCopy: true, Available: true }
                    && copy.Generation == journal.Generation);
            if (offerCode) journal.CodePrompted = true;
            await _store.SaveAsync(journal, token).ConfigureAwait(false);
            ShouldOfferCode = offerCode && action != NetworkAction.ResetCode;
            Publish(journal);
        }
        catch
        {
            // A cancellation can land between reading two copies, after only the first receipt advanced.
            // Resume from the last atomic journal, so its digest can never suppress an uncommitted merge.
            _journal?.Clear();
            _journal = null;
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reads independent origins with a bounded fan-out. The caller still merges in the
    /// original order and never shares mutable receipts between requests.</summary>
    private static async Task<(T? Value, Exception? Failure)[]> ReadIndependentAsync<T>(
        NetworkSession[] sessions, Func<NetworkSession, CancellationToken, Task<T>> read, CancellationToken token)
    {
        if (sessions.Length == 0) return [];
        var results = new (T? Value, Exception? Failure)[sessions.Length];
        if (sessions.Length == 1) await ReadAsync(0, token).ConfigureAwait(false);
        else
            await Parallel.ForEachAsync(Enumerable.Range(0, sessions.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = token
            }, ReadAsync).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return results;

        async ValueTask ReadAsync(int index, CancellationToken ct)
        {
            try { results[index].Value = await read(sessions[index], ct).ConfigureAwait(false); }
            catch (Exception error) when (Recoverable(error, ct)) { results[index].Failure = error; }
        }
    }

    private static bool Matches(NetworkSession session, IReadOnlyList<StoredServerContext> stored) =>
        session.UserId != Guid.Empty && session.InstanceId != Guid.Empty && session.DeviceId != Guid.Empty &&
        !session.Info.SetupRequired && !string.IsNullOrWhiteSpace(session.AccessToken) &&
        stored.Any(saved => saved is { Hidden: false, SetupRequired: false } && saved.InstanceId == session.InstanceId &&
            saved.UserId == session.UserId && saved.ServerAddress == session.Address &&
            saved.DeviceId == session.DeviceId && !string.IsNullOrEmpty(saved.ProfileSecret) &&
            !string.IsNullOrEmpty(saved.ProfileIdentityKey));

    private NetworkSession[] Observe(NetworkJournal journal, IReadOnlyList<NetworkSession> sessions,
        IReadOnlyList<StoredServerContext> captured)
    {
        foreach (var (id, receipt) in journal.Servers.ToArray())
        {
            if (!captured.Any(item => item.InstanceId == id && item.UserId == receipt.UserId))
            {
                journal.Servers.Remove(id);
                continue;
            }
            receipt.Available = false;
            receipt.State = receipt.Deleted ? NetworkCopyState.Deleted : NetworkCopyState.Unknown;
        }

        var active = sessions.Where(s => Matches(s, captured)).DistinctBy(s => s.InstanceId).ToArray();
        foreach (var session in active)
        {
            if (!journal.Servers.TryGetValue(session.InstanceId, out var receipt))
            {
                receipt = new NetworkReceipt
                {
                    UserId = session.UserId,
                    Name = session.Info.Name,
                    Address = session.Address
                };
                journal.Servers.Add(session.InstanceId, receipt);
            }
            var capabilities = session.Info.Network;
            var enabled = capabilities is { Enabled: true, Profiles: true };
            if (receipt.ProfilesEnabled == false && enabled) _newlyEnabled.Add(session.InstanceId);
            receipt.Name = session.Info.Name;
            receipt.Address = session.Address;
            receipt.ProfilesEnabled = enabled;
            receipt.CanContribute = capabilities is { Enabled: true, Recommendations: true };
            receipt.WasSource |= receipt.CanContribute;
            if (capabilities is not null) receipt.RetentionDays = capabilities.RetentionDays;
            receipt.State = !enabled ? NetworkCopyState.Unavailable :
                receipt.Deleted ? NetworkCopyState.Deleted :
                journal.SyncEnabled ? NetworkCopyState.Pending : NetworkCopyState.Paused;
        }
        return active;
    }

    /// <summary>A restored profile can include saved accounts that are offline during the first reset.</summary>
    private static void RememberUnverifiedLocations(NetworkJournal journal, IReadOnlyList<StoredServerContext> saved,
        bool withdrawing, bool rotating)
    {
        foreach (var server in saved)
        {
            if (server.Hidden || server.SetupRequired || server.UserId == Guid.Empty || server.InstanceId == Guid.Empty ||
                string.IsNullOrEmpty(server.ProfileSecret) || string.IsNullOrEmpty(server.ProfileIdentityKey)) continue;
            if (!journal.Servers.TryGetValue(server.InstanceId, out var receipt))
            {
                receipt = new NetworkReceipt
                {
                    UserId = server.UserId,
                    Address = server.ServerAddress,
                    Name = server.ServerName ?? server.ServerAddress.Host,
                    WithdrawalPending = withdrawing
                };
                journal.Servers.Add(server.InstanceId, receipt);
            }
            // Keep the previous key until every possible copy has been checked. A successful read of
            // an empty location releases this provisional receipt.
            if (journal.Generation == Guid.Empty || receipt.Generation != Guid.Empty ||
                receipt.Revision != 0 || !journal.AwaitingBaseline && !rotating) continue;
            receipt.Generation = journal.Generation;
            receipt.PossibleCopy = true;
        }
    }

    private async Task ApplyActionAsync(NetworkJournal journal, NetworkSession[] sessions,
        NetworkAction action, Guid? id, string? code, CancellationToken token)
    {
        var receipt = id is { } key ? journal.Servers.GetValueOrDefault(key) : null;
        switch (action)
        {
            case NetworkAction.EnableSync:
            case NetworkAction.DisableSync:
                journal.SyncEnabled = action == NetworkAction.EnableSync;
                if (!journal.SyncEnabled)
                {
                    foreach (var server in journal.Servers.Values)
                    {
                        server.ResumeRevision = null;
                        server.WriteDigest = null;
                        server.WriteId = null;
                        if (server.State == NetworkCopyState.Pending) server.State = NetworkCopyState.Paused;
                    }
                }
                break;
            case NetworkAction.DisableRecommendations:
            case NetworkAction.EnableRecommendations:
                journal.ExplicitWithdrawal = action == NetworkAction.DisableRecommendations;
                SetDecision(journal, action == NetworkAction.EnableRecommendations, checked(journal.Decision + 1));
                break;
            case NetworkAction.ResetCode:
                if (!sessions.Any(s => s.Info.Network is { Enabled: true, Profiles: true }))
                    throw new InvalidOperationException("A verified session is required.");
                var previous = journal.Generation;
                foreach (var server in journal.Servers.Values)
                {
                    if (server.ConflictingGeneration is { } conflict)
                    {
                        // Only the explicit second reset authorizes reconciling this particular competing branch.
                        server.Generation = conflict;
                        server.ConflictingGeneration = null;
                        server.ContentHash = null;
                    }
                    else if (server.Generation == Guid.Empty && (server.ProfilesEnabled == true || server.WriteId.HasValue))
                    {
                        server.Generation = previous;
                        server.PossibleCopy = true;
                    }
                }
                IssueCode(journal);
                foreach (var server in journal.Servers.Values.Where(server => server.PossibleCopy))
                    server.ResetPending = true;
                break;
            case NetworkAction.DeleteCopy when receipt is { HasCopy: true }:
                receipt.DeleteId ??= Guid.NewGuid();
                receipt.DeleteRevision = receipt.Revision;
                receipt.ResumeRevision = null;
                break;
            case NetworkAction.ResumeCopy when receipt is { Deleted: true } && journal.SyncEnabled:
                receipt.ResumeRevision = receipt.Revision;
                break;
            case NetworkAction.UnlockCopy when receipt is not null && code is not null:
                var session = sessions.FirstOrDefault(x => x.InstanceId == id)
                    ?? throw new InvalidOperationException("The selected server is unavailable.");
                await UnlockAsync(journal, session, code, token).ConfigureAwait(false);
                break;
            case NetworkAction.Retry:
                break;
            case NetworkAction.ExportZip:
            default:
                throw new InvalidOperationException("The action is not available for this copy.");
        }
    }

    private static void IssueCode(NetworkJournal journal)
    {
        var code = NetworkRecoveryCode.Generate();
        var highest = journal.Servers.Values.Select(receipt => receipt.Generation)
            .Append(journal.Generation).Max(NetworkGeneration.Epoch);
        journal.ReplaceKey(NetworkGeneration.Next(highest), NetworkRecoveryCode.DeriveSyncKey(code), code);
    }

    private async Task<bool> ProjectAsync(NetworkJournal journal, IReadOnlyList<StoredServerContext> captured,
        NetworkLocalProfile? before, CancellationToken token, PackedNetworkProfile? packed = null)
    {
        var view = journal.Document;
        var replay = journal.PendingConnections;
        var prior = captured.GroupBy(item => item.InstanceId).ToDictionary(group => group.Key, group => group.First());
        if (before is null && journal.ProjectionBase is { } baseline)
        {
            before = await projection.CaptureAsync([], token).ConfigureAwait(false);
            view = journal.Document.PreserveLocalEdits(baseline, before, journal.Author);
        }

        IReadOnlyList<StoredServerContext> changed;
        try
        {
            changed = await coordinator.ApplyNetworkConnectionsAsync(captured,
                (LinkedProfileCredential[])[.. journal.Document.Connections().Where(item => NeedsProjection(item.InstanceId))],
                journal.Document.RemovedConnections().Where(NeedsProjection).ToHashSet(), token,
                (NetworkBookmark[])[.. journal.Document.Bookmarks().Where(item => NeedsProjection(item.InstanceId))],
                CheckpointAsync).ConfigureAwait(false);
        }
        catch (NetworkProjectionConflictException)
        {
            foreach (var receipt in journal.Servers.Values) receipt.State = NetworkCopyState.Conflict;
            return false;
        }
        if (replay is { Count: > 0 })
            changed = (StoredServerContext[])[.. changed.Concat(captured.Where(item => replay.ContainsKey(item.InstanceId)))
                .DistinctBy(item => item.InstanceId)];
        await projection.ApplyAsync(view, before, changed, CancellationToken.None).ConfigureAwait(false);
        journal.ApplyPending = false;
        journal.PendingConnections = null;
        journal.ProjectionBase = null;
        await _store.SaveAsync(journal, CancellationToken.None, packed).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return true;

        // After a crash the vault can already contain the new record, or even a later local login.
        // Replay only writes planned at the checkpoint whose original membership still matches.
        bool NeedsProjection(Guid id) => replay is null || replay.TryGetValue(id, out var expected) &&
            NetworkConnectionStamp.From(prior.GetValueOrDefault(id)) == expected;

        Task CheckpointAsync(IReadOnlyList<StoredServerContext> updates, CancellationToken ct)
        {
            journal.PendingConnections ??= updates.ToDictionary(item => item.InstanceId,
                item => NetworkConnectionStamp.From(prior.GetValueOrDefault(item.InstanceId)));
            if (before is not null && journal.ProjectionBase is null)
                journal.ProjectionBase = journal.Document.LocalSnapshot(before, journal.Author).Fields
                    .ToDictionary(item => item.Key, item => item.Value.Text, StringComparer.Ordinal);
            return _store.SaveAsync(journal, ct, packed);
        }
    }

    private void Publish(NetworkJournal journal)
    {
        Registrations = journal.Document.Registrations();
        var copies = journal.Servers.Where(pair => pair.Value.ProfilesEnabled == true || pair.Value.WasSource || pair.Value.PossibleCopy ||
            pair.Value.HasCopy || pair.Value.ResetPending || pair.Value.Deleted || pair.Value.WithdrawalPending)
            .Select(pair => new NetworkCopyStatus(pair.Key, pair.Value.Name, pair.Value.Address,
                pair.Value.State, pair.Value.LastSuccess, pair.Value.RetentionDays, pair.Value.ResetPending,
                pair.Value.WithdrawalPending, pair.Value.HasCopy, pair.Value.Available, pair.Value.ContributionFailed,
                pair.Value.ProfilesEnabled == true))
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Status = new NetworkStatus(journal.SyncEnabled, journal.Participating, journal.RecoveryCode is not null, copies,
            journal.Root is not null)
        {
            CodeReminder = journal is { CodePrompted: true, CodeOffered: false, RecoveryCode: not null }
        };
        foreach (var copy in copies)
            if (_newlyEnabled.Remove(copy.InstanceId)) ProfilesEnabled?.Invoke(copy);
    }

    private static bool Recoverable(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is AppApiException or HttpRequestException or
            OperationCanceledException or TimeoutException or IOException or InvalidDataException or
            CryptographicException or JsonException or FormatException or ArgumentException or
            NetworkIdentityConflictException or OverflowException;

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _journal?.Clear();
            _journal = null;
            _store.Dispose();
        }
        finally { _gate.Release(); }
    }
}
