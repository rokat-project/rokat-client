using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Core;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Persists one protected inbox transaction per server profile, including its ratchet and materialized history.</summary>
internal sealed class DirectMessageLocalStore
{
    internal const string Folder = "DirectMessages";
    internal const string ChangesFolder = ".changes";
    private const int MaximumChanges = 128;
    private const long MinimumCheckpointBytes = 512 * 1024;

    private static readonly ConcurrentDictionary<string, InboxFileAccess> InboxGates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _directory;
    private readonly IProfileFileAccess _profileFileAccess;
    private readonly ConcurrentDictionary<string, JournalPosition> _positions = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRetireFailureLogAt, _retireFailures;

    public DirectMessageLocalStore(string dataDirectory, IProfileFileAccess profileFileAccess)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(profileFileAccess);
        _directory = Path.Combine(Path.GetFullPath(dataDirectory), Folder);
        _profileFileAccess = profileFileAccess;
    }

    public async Task<IReadOnlyList<DirectInboxLoadResult>> LoadAllAsync(CancellationToken token)
    {
        string[] paths;
        try { paths = Directory.GetFiles(_directory, "*.dat"); }
        catch (DirectoryNotFoundException) { return []; }

        var result = new List<DirectInboxLoadResult>();
        foreach (var path in paths)
        {
            var access = AccessFor(path);
            await access.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var inbox = ReadCore(path, _profileFileAccess, token, out var position);
                _positions[path] = position with { Publication = access.Publication };
                result.Add(new DirectInboxLoadResult(inbox, path, Guid.Empty, Guid.Empty));
                TryCleanOldChanges(path, inbox.CheckpointId);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  CryptographicException or JsonException or
                                                  InvalidDataException or FormatException or ArgumentException)
            {
                var name = Path.GetFileNameWithoutExtension(path).Split('-');
                var instanceId = name.Length == 2 && Guid.TryParseExact(name[0], "N", out var instance)
                    ? instance
                    : Guid.Empty;
                var profileId = name.Length == 2 && Guid.TryParseExact(name[1], "N", out var profile)
                    ? profile
                    : Guid.Empty;
                result.Add(new DirectInboxLoadResult(null, path, instanceId, profileId));
            }
            finally
            {
                access.Gate.Release();
            }
        }

        return result;
    }

    public async Task SaveAsync(DirectInboxFile inbox, DirectInboxState? previous, CancellationToken token,
        bool rewriteCheckpoint = false)
    {
        var destination = Path.Combine(_directory, GetFileName(inbox.InstanceId, inbox.ProfileId));
        var access = AccessFor(destination);
        await access.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_positions.TryGetValue(destination, out var position))
            {
                if (File.Exists(destination)) throw new IOException("A direct-message inbox already exists on disk.");
                await WriteCheckpointAsync(inbox, destination, access, token).ConfigureAwait(false);
                return;
            }

            if (position.Publication != access.Publication || !ReferenceEquals(previous, position.State))
                throw new IOException("The local direct-message history was changed by another writer.");
            if (rewriteCheckpoint || position.CheckpointId == Guid.Empty ||
                position.State.InboxId != inbox.State.InboxId ||
                position.Revision >= MaximumChanges ||
                position.JournalBytes >= Math.Max(MinimumCheckpointBytes, position.CheckpointBytes / 4))
            {
                await WriteCheckpointAsync(inbox, destination, access, token).ConfigureAwait(false);
                return;
            }

            var delta = DirectInboxDelta.Between(previous, inbox.State, out var removedMessageText);
            if (removedMessageText)
            {
                await WriteCheckpointAsync(inbox, destination, access, token).ConfigureAwait(false);
                return;
            }

            var entry = new DirectInboxJournalEntry(position.CheckpointId, position.Revision + 1, delta);
            var bytes = await WriteStoredAsync(_profileFileAccess,
                ChangePath(destination, entry.CheckpointId, entry.Revision),
                JsonSerializer.SerializeToUtf8Bytes(entry, DirectMessageJsonContext.Default.DirectInboxJournalEntry),
                replace: false, token).ConfigureAwait(false);
            _positions[destination] = position with
            {
                Revision = entry.Revision,
                JournalBytes = position.JournalBytes + bytes,
                State = inbox.State,
                Publication = ++access.Publication
            };
        }
        finally
        {
            access.Gate.Release();
        }
    }

    private async Task WriteCheckpointAsync(DirectInboxFile inbox, string destination, InboxFileAccess access,
        CancellationToken token)
    {
        var checkpoint = inbox with { CheckpointId = Guid.NewGuid() };
        var bytes = await WriteStoredAsync(_profileFileAccess, destination,
            JsonSerializer.SerializeToUtf8Bytes(checkpoint, DirectMessageJsonContext.Default.DirectInboxFile),
            replace: true, token).ConfigureAwait(false);
        _positions[destination] = new JournalPosition(checkpoint.CheckpointId, 0, bytes, 0, inbox.State, ++access.Publication);
        TryCleanOldChanges(destination, checkpoint.CheckpointId);
    }

    private static async Task<long> WriteStoredAsync(IProfileFileAccess profileFileAccess, string destination,
        byte[] serialized, bool replace,
        CancellationToken token)
    {
        try
        {
            return await profileFileAccess.WriteDurableAsync(destination, serialized, replace, token)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(serialized);
        }
    }

    internal static async Task<DirectInboxFile> ReadAsync(string path, IProfileFileAccess profileFileAccess,
        CancellationToken token)
    {
        var access = AccessFor(path);
        await access.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return ReadCore(path, profileFileAccess, token, out _);
        }
        finally
        {
            access.Gate.Release();
        }
    }

    private static DirectInboxFile ReadCore(string path, IProfileFileAccess profileFileAccess,
        CancellationToken token, out JournalPosition position)
    {
        token.ThrowIfCancellationRequested();
        var checkpoint = Validate(ReadStored<DirectInboxFile>(profileFileAccess, path, DirectMessageJsonContext.Default.DirectInboxFile,
            out var checkpointBytes), path);
        var state = checkpoint.State;
        var journal = ChangeDirectory(path, checkpoint.CheckpointId);
        long journalBytes = 0;
        var revision = 0;
        if (checkpoint.CheckpointId != Guid.Empty && Directory.Exists(journal))
        {
            var files = Directory.GetFiles(journal, "*.delta");
            if (files.Length > MaximumChanges)
                throw new InvalidDataException("The inbox journal has too many entries.");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                revision++;
                if (!file.Equals(ChangePath(path, checkpoint.CheckpointId, revision),
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The inbox journal is missing an entry.");
                var entry = ReadStored<DirectInboxJournalEntry>(profileFileAccess, file,
                    DirectMessageJsonContext.Default.DirectInboxJournalEntry,
                    out var entryBytes);
                if (entry is null || entry.CheckpointId != checkpoint.CheckpointId || entry.Revision != revision ||
                    entry.Delta is null)
                    throw new InvalidDataException("Invalid direct-message journal entry.");
                state = entry.Delta.Apply(state);
                journalBytes += entryBytes;
            }
        }

        var restored = Validate(checkpoint with { State = state }, path);
        position = new JournalPosition(checkpoint.CheckpointId, revision, checkpointBytes, journalBytes, restored.State);
        return restored;
    }

    private static T? ReadStored<T>(IProfileFileAccess profileFileAccess, string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        out long storedLength)
    {
        var bytes = profileFileAccess.Read(path, out storedLength);
        try
        {
            return JsonSerializer.Deserialize(bytes, type);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string ChangeDirectory(string path, Guid checkpointId) =>
        Path.Combine(Path.GetDirectoryName(path)!, ChangesFolder, Path.GetFileNameWithoutExtension(path),
            checkpointId.ToString("N"));

    private static string ChangePath(string path, Guid checkpointId, int revision) =>
        Path.Combine(ChangeDirectory(path, checkpointId), FormattableString.Invariant($"{revision:D3}.delta"));

    private static InboxFileAccess AccessFor(string path) => InboxGates.GetOrAdd(path, static _ => new InboxFileAccess());

    public async Task CleanInactiveChangesAsync(Guid instanceId, Guid profileId, CancellationToken token)
    {
        var path = Path.Combine(_directory, GetFileName(instanceId, profileId));
        var access = AccessFor(path);
        await access.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_positions.TryGetValue(path, out var position)) return;
            if (position.Publication != access.Publication)
                throw new IOException("The local direct-message history was changed by another writer.");
            CleanOldChanges(path, position.CheckpointId);
        }
        finally
        {
            access.Gate.Release();
        }
    }

    private void TryCleanOldChanges(string path, Guid activeCheckpoint)
    {
        try
        {
            CleanOldChanges(path, activeCheckpoint);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _retireFailures);
            var now = Environment.TickCount64;
            var next = Volatile.Read(ref _nextRetireFailureLogAt);
            if (now >= next && Interlocked.CompareExchange(ref _nextRetireFailureLogAt, now + 60_000, next) == next)
                ClientFailureDiagnostics.Record(exception, "DirectMessage.LocalJournal", stage: "RetireJournal",
                    count: Interlocked.Exchange(ref _retireFailures, 0));
        }
    }

    private static void CleanOldChanges(string path, Guid activeCheckpoint)
    {
        var root = Path.GetDirectoryName(ChangeDirectory(path, activeCheckpoint))!;
        if (!Directory.Exists(root)) return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Path.GetDirectoryName(root)!) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The direct-message journal directory is a reparse point.");

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var checkpoint) ||
                checkpoint == activeCheckpoint) continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("An inactive direct-message journal is a reparse point.");
            foreach (var file in Directory.EnumerateFiles(directory))
                if (Path.GetExtension(file) is ".delta" or ".tmp")
                    File.Delete(file);
            Directory.Delete(directory);
        }
    }

    internal static DirectInboxFile Validate(DirectInboxFile? inbox, string path)
    {
        if (inbox is not { Version: 1, State: { } state } || inbox.InstanceId == Guid.Empty ||
            inbox.ProfileId == Guid.Empty ||
            !Path.GetFileName(path).Equals(GetFileName(inbox.InstanceId, inbox.ProfileId),
                StringComparison.OrdinalIgnoreCase) ||
            state.InboxId == Guid.Empty || state.Generation < 0 || state.ServerName is null ||
            state.Accepted is null || state.PendingPreKeys is null || state.Outbox is null ||
            state.Conversations is null ||
            state.Outbox.Any(item => item is not { Operation: not null, Request: not null }) ||
            state.Conversations.Values.Any(item => item is not { Operations: { } operations, Sessions: not null } ||
                                                   operations.Any(operation => operation is null)))
            throw new InvalidDataException("Invalid direct-message inbox file.");
        return inbox;
    }

    /// <summary>Creates a portable inbox copy without local paths, ratchets, or transport ciphertext.</summary>
    internal static DirectInboxFile PrepareForArchive(DirectInboxFile inbox)
    {
        var conversations = inbox.State.Conversations.ToDictionary(
            pair => pair.Key,
            pair => pair.Value with
            {
                Sessions = new Dictionary<string, DirectPeerSession>(),
                PendingIdentity = pair.Value.VerifiedFingerprint is null
                    ? pair.Value.PendingIdentity : pair.Value.PendingIdentity ?? pair.Value.PeerProfileKey,
                VerifiedFingerprint = null,
                Files = pair.Value.Files?.Select(file => file with { LocalPath = null }).ToArray()
            });
        var admitted = conversations.Values.SelectMany(dialog => dialog.Operations)
            .Select(operation => operation.OperationId).ToHashSet();
        var outbox = inbox.State.Outbox.Where(item => item.Operation.Kind == DirectOperationKind.Message ||
            item.IsMutation && admitted.Contains(item.Operation.OperationId) &&
            item.Status != DirectMessageDeliveryStatus.Unknown)
            .Select(item => item with
            {
                Status = item.Status == DirectMessageDeliveryStatus.Unknown
                    ? DirectMessageDeliveryStatus.Rejected : item.Status,
                ExpectedPeerKey = null,
                Request = item.Request with { InboxId = Guid.Empty, Copies = [] }
            }).ToArray();
        return inbox with
        {
            CheckpointId = Guid.Empty,
            State = DirectInboxState.New(inbox.State.ServerName) with
            {
                Conversations = conversations,
                Outbox = outbox,
                ProfilePublicKey = inbox.State.ProfilePublicKey
            }
        };
    }

    internal static string GetFileName(Guid instanceId, Guid profileId) => $"{instanceId:N}-{profileId:N}.dat";

    private sealed record JournalPosition(
        Guid CheckpointId,
        int Revision,
        long CheckpointBytes,
        long JournalBytes,
        DirectInboxState State,
        long Publication = 0);

    /// <summary>Serializes publication and replay for one file and detects stale writers in this process.</summary>
    private sealed class InboxFileAccess
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long Publication { get; set; }
    }
}

internal sealed record DirectInboxLoadResult(DirectInboxFile? Inbox, string Path, Guid InstanceId, Guid ProfileId);

internal sealed record DirectInboxJournalEntry(Guid CheckpointId, int Revision, DirectInboxDelta Delta);
