using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Application.Network;

/// <summary>Persists per-server receipts and intentions, never live session tokens or invitation links.</summary>
internal sealed class NetworkReceipt
{
    public required Guid UserId { get; set; }
    public required Uri Address { get; set; }
    public required string Name { get; set; }
    public bool? ProfilesEnabled { get; set; }
    public bool CanContribute { get; set; }
    public int RetentionDays { get; set; }
    public long Revision { get; set; }
    public Guid Generation { get; set; }
    public byte[]? ContentHash { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    public bool Deleted { get; set; }
    public bool ResetPending { get; set; }
    public bool WithdrawalPending { get; set; }
    public bool HasCopy { get; set; }
    public Guid? ConflictingGeneration { get; set; }
    public bool PossibleCopy { get; set; }
    public Guid? WriteId { get; set; }
    public byte[]? WriteDigest { get; set; }
    public Guid? DeleteId { get; set; }
    public long? ResumeRevision { get; set; }
    public long? DeleteRevision { get; set; }
    public bool WasSource { get; set; }
    [JsonIgnore] public NetworkCopyState State { get; set; }
    [JsonIgnore] public bool Available { get; set; }
    [JsonIgnore] public bool ContributionFailed { get; set; }
}

/// <summary>Identifies the local connection observed before a projection, without persisting its secrets.</summary>
internal sealed record NetworkConnectionStamp(Guid UserId, Guid DeviceId, Uri Address, bool Hidden,
    bool SetupRequired, string DisplayName, string? ServerName)
{
    internal static NetworkConnectionStamp? From(StoredServerContext? value) => value is null
        ? null : new NetworkConnectionStamp(value.UserId, value.DeviceId, value.ServerAddress, value.Hidden,
            value.SetupRequired, value.DisplayName, value.ServerName);
}

/// <summary>Local device keys, version history and pending work. The portable document is an independently bounded block.</summary>
internal sealed class NetworkJournal
{
    public int Version { get; set; } = 1;
    public Guid Author { get; set; } = Guid.NewGuid();
    public byte[] DevicePrivateKey { get; set; } = NetworkProtection.CreateDeviceKey();
    public bool SyncEnabled { get; set; } = true;
    public bool Participating { get; set; } = true;
    public bool ExplicitWithdrawal { get; set; }
    public bool AwaitingBaseline { get; set; }
    public long Decision { get; set; }
    public Guid Generation { get; set; }
    public byte[]? Root { get; set; }
    public string? RecoveryCode { get; set; }
    public bool CodeOffered { get; set; }
    public bool CodePrompted { get; set; }
    public Dictionary<Guid, byte[]> Superseded { get; set; } = [];
    public HashSet<Guid> Retired { get; set; } = [];
    public Dictionary<Guid, NetworkReceipt> Servers { get; set; } = [];
    public bool ApplyPending { get; set; }
    public Dictionary<Guid, NetworkConnectionStamp?>? PendingConnections { get; set; }
    public Dictionary<string, string?>? ProjectionBase { get; set; }

    [JsonIgnore] public NetworkDocument Document { get; set; } = null!;

    public static NetworkJournal Create(NetworkLinkIdentity identity) => new()
    {
        Document = new NetworkDocument(identity.VoteSeed),
        Participating = identity.Participating,
        Decision = identity.DecisionRevision,
        Generation = identity.Generation,
        AwaitingBaseline = identity.SyncKey is not null,
        Root = identity.SyncKey
    };

    internal NetworkLinkIdentity Link() =>
        new(Document.VoteSeed, Generation, Root, Participating, Decision);

    internal void ReplaceKey(Guid generation, byte[] key, string? code)
    {
        if (Root is not null && Generation != generation)
        {
            Superseded[Generation] = Root;
            Retired.Add(Generation);
        }
        Generation = generation;
        Root = key;
        RecoveryCode = code;
        CodeOffered = code is null;
        CodePrompted = false;
        foreach (var receipt in Servers.Values)
        {
            receipt.ResetPending = receipt.Generation != Guid.Empty && receipt.Generation != generation;
            if (receipt.ResetPending) receipt.Available = false;
        }
    }

    internal void ForgetUnusedKeys()
    {
        foreach (var id in Superseded.Keys.Where(id => !Servers.Values.Any(x =>
                     x.ResetPending && x.Generation == id)).ToArray())
        {
            CryptographicOperations.ZeroMemory(Superseded[id]);
            Superseded.Remove(id);
        }
    }

    internal void Clear()
    {
        CryptographicOperations.ZeroMemory(DevicePrivateKey);
        if (Root is not null) CryptographicOperations.ZeroMemory(Root);
        foreach (var bytes in Superseded.Values) CryptographicOperations.ZeroMemory(bytes);
    }
}

[JsonSerializable(typeof(NetworkJournal))]
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
internal sealed partial class NetworkJournalJson : JsonSerializerContext;

/// <summary>Authenticates and atomically replaces a single device-local journal under the vault's own key.</summary>
internal sealed class NetworkJournalStore(PasswordCredentialStore vault) : IDisposable
{
    private const int MaximumMetadata = 16 * 1024 * 1024;
    private const string Purpose = "network/journal/v1";
    private byte[]? _key;
    private NetworkDocument? _savedDocument;
    private long _savedClock;
    private byte[]? _savedDocumentDigest;
    private byte[]? _savedMetadataDigest;
    private byte[]? _publishedKey;
    private byte[]? _publishedSeed;
    private Guid _publishedGeneration;
    private long _publishedDecision;
    private bool _publishedParticipation;

    public async Task<NetworkJournal> OpenAsync(CancellationToken token)
    {
        var keys = await vault.GetNetworkKeysAsync(token).ConfigureAwait(false);
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        _key = keys.LocalKey ?? throw new InvalidDataException();
        _savedDocument = null;
        _savedMetadataDigest = null;
        _savedDocumentDigest = null;
        Remember(keys.Identity);
        var path = vault.NetworkStatePath;
        if (!File.Exists(path)) return NetworkJournal.Create(keys.Identity);
        if (new FileInfo(path).Length > MaximumMetadata + NetworkProtection.MaximumPayload + 64)
            throw new InvalidDataException("Invalid Network journal length.");
        var file = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        var plain = ProfileFileEncryption.Decrypt(file, _key, Purpose);
        try
        {
            if (plain.Length < 4) throw new InvalidDataException();
            var size = BinaryPrimitives.ReadInt32LittleEndian(plain);
            if (size is < 1 or > MaximumMetadata || size > plain.Length - 4) throw new InvalidDataException();
            var journal = JsonSerializer.Deserialize(plain.AsSpan(4, size), NetworkJournalJson.Default.NetworkJournal)
                ?? throw new InvalidDataException();
            var packed = plain.AsSpan(4 + size).ToArray();
            byte[] contentHash;
            try { journal.Document = NetworkProfileFormat.Unpack(packed, out contentHash); }
            finally { CryptographicOperations.ZeroMemory(packed); }
            var hasRoot = journal.Root is not null;
            if (journal.Version != 1 || journal.Author == Guid.Empty || journal.Decision < 0 ||
                hasRoot != (journal.Generation != Guid.Empty) ||
                journal.Root is { Length: not 32 })
                throw new InvalidDataException("Invalid Network journal identity.");
            _ = NetworkProtection.DevicePublicKey(journal.DevicePrivateKey);
            RememberSnapshot(journal.Document, SHA256.HashData(plain.AsSpan(4, size)), contentHash);
            AdoptLink(journal, keys.Identity);
            return journal;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>Observes identity changes committed while the journal was already open.</summary>
    public async Task<IReadOnlyList<StoredServerContext>> ReadSnapshotAsync(NetworkJournal journal, CancellationToken token)
    {
        var (contexts, identity) = await vault.ReadNetworkSnapshotAsync(token).ConfigureAwait(false);
        if (identity is null) throw new InvalidDataException("Missing Network identity.");
        if (_publishedDecision == identity.DecisionRevision &&
            _publishedParticipation == identity.Participating &&
            _publishedGeneration == identity.Generation &&
            identity.VoteSeed.AsSpan().SequenceEqual(_publishedSeed) &&
            identity.SyncKey.AsSpan().SequenceEqual(_publishedKey))
            return contexts;

        AdoptLink(journal, identity);
        Remember(identity);
        return contexts;
    }

    private static void AdoptLink(NetworkJournal journal, NetworkLinkIdentity identity)
    {
        // A restored identity replaces a provisional seed, including when profile storage is off.
        // During code unlock the journal is durable first. Its established root wins over a provisional vault.
        if (!CryptographicOperations.FixedTimeEquals(journal.Document.VoteSeed, identity.VoteSeed))
        {
            if (journal.Root is null) journal.Document = new NetworkDocument(journal.Document, identity.VoteSeed);
            else if (identity.SyncKey is not null) throw new InvalidDataException("Mismatched Network journal identity.");
        }
        if (journal.Root is null && identity.SyncKey is { } transferred)
        {
            journal.ReplaceKey(identity.Generation, transferred, null);
            journal.AwaitingBaseline = true;
        }
        if (identity.DecisionRevision < journal.Decision ||
            identity.DecisionRevision == journal.Decision && (identity.Participating || !journal.Participating)) return;

        journal.Decision = identity.DecisionRevision;
        journal.Participating = identity.Participating;
        foreach (var receipt in journal.Servers.Values)
            receipt.WithdrawalPending = !identity.Participating && receipt.WasSource;
    }

    // A merge always creates a new document. Local field edits advance its clock.
    // Keep only hashes, never an extra copy of packed credentials, between synchronizations.
    internal byte[]? SavedDigest(NetworkDocument document) =>
        ReferenceEquals(document, _savedDocument) && document.Clock == _savedClock ? _savedDocumentDigest : null;

    private void RememberSnapshot(NetworkDocument document, byte[] metadataDigest, byte[] documentDigest)
    {
        _savedDocument = document;
        _savedClock = document.Clock;
        _savedMetadataDigest = metadataDigest;
        _savedDocumentDigest = documentDigest;
    }

    public async Task SaveAsync(NetworkJournal journal, CancellationToken token, PackedNetworkProfile? packed = null)
    {
        if (_key is null) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(journal, NetworkJournalJson.Default.NetworkJournal);
        try
        {
            if (metadata.Length > MaximumMetadata) throw new InvalidDataException("Too many pending changes.");
            var metadataDigest = SHA256.HashData(metadata);
            if (SavedDigest(journal.Document) is null || !metadataDigest.AsSpan().SequenceEqual(_savedMetadataDigest))
                await WriteSnapshotAsync(journal.Document, metadata, metadataDigest, packed, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(metadata); }

        if (_publishedDecision != journal.Decision || _publishedParticipation != journal.Participating ||
            _publishedGeneration != journal.Generation ||
            !journal.Root.AsSpan().SequenceEqual(_publishedKey) ||
            !journal.Document.VoteSeed.AsSpan().SequenceEqual(_publishedSeed))
        {
            var identity = journal.Link();
            await vault.SaveNetworkIdentityAsync(identity, _publishedSeed, token).ConfigureAwait(false);
            Remember(identity);
        }
    }

    private async Task WriteSnapshotAsync(NetworkDocument document, byte[] metadata, byte[] metadataDigest,
        PackedNetworkProfile? packed, CancellationToken token)
    {
        var (profile, documentDigest) = packed ?? NetworkProfileFormat.PackSnapshot(document);
        try
        {
            if (documentDigest.AsSpan().SequenceEqual(_savedDocumentDigest) &&
                metadataDigest.AsSpan().SequenceEqual(_savedMetadataDigest))
            {
                RememberSnapshot(document, metadataDigest, documentDigest);
                return;
            }

            var plain = new byte[checked(4 + metadata.Length + profile.Length)];
            byte[] file;
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(plain, metadata.Length);
                metadata.CopyTo(plain, 4);
                profile.CopyTo(plain, 4 + metadata.Length);
                file = ProfileFileEncryption.Encrypt(plain, _key!, Purpose);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }

            var path = vault.NetworkStatePath;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, file, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, true);
                RememberSnapshot(document, metadataDigest, documentDigest);
            }
            finally { File.Delete(temporary); }
        }
        finally { if (packed is null) CryptographicOperations.ZeroMemory(profile); }
    }

    private void Remember(NetworkLinkIdentity identity)
    {
        _publishedGeneration = identity.Generation;
        _publishedDecision = identity.DecisionRevision;
        _publishedParticipation = identity.Participating;
        if (_publishedKey is not null) CryptographicOperations.ZeroMemory(_publishedKey);
        _publishedKey = identity.SyncKey?.ToArray();
        if (_publishedSeed is not null) CryptographicOperations.ZeroMemory(_publishedSeed);
        _publishedSeed = [.. identity.VoteSeed];
    }

    public void Dispose()
    {
        _savedDocument = null;
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        if (_publishedSeed is not null) CryptographicOperations.ZeroMemory(_publishedSeed);
        if (_publishedKey is not null) CryptographicOperations.ZeroMemory(_publishedKey);
    }
}
