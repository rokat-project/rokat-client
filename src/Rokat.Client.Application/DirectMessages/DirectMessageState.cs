using System.Text.Json.Serialization;
using Rokat.Client.Core.DirectMessages;

namespace Rokat.Client.Application.DirectMessages;

public readonly record struct DirectConversationKey(Guid InstanceId, Guid ProfileId, Guid PeerId);

internal readonly record struct DirectMessageDelivery(
    Guid MessageId,
    DirectMessageDeliveryStatus Status,
    bool ResultUnknown,
    DirectOperationKind Kind = DirectOperationKind.Message,
    long LogicalTime = 0,
    Guid OperationId = default,
    DateTimeOffset CreatedUtc = default);

/// <summary>Captures the immutable inputs used to project one direct-message history.</summary>
internal readonly record struct DirectMessageHistorySnapshot(
    IReadOnlyList<DirectOperation>? Operations,
    IReadOnlyDictionary<Guid, string>? SearchIndex,
    IReadOnlyList<DirectMessageDelivery> Delivery,
    Guid LocalUserId)
{
    internal DirectConversation? UnreadConversation { get; init; }

    /// <summary>Returns the locally unread incoming messages when the caller needs the read boundary.</summary>
    public IReadOnlySet<Guid>? UnreadMessageIds => DirectConversationHistory.GetUnreadMessageIds(UnreadConversation);

    public bool HasSameMessages(DirectMessageHistorySnapshot other) =>
        ReferenceEquals(Operations, other.Operations) &&
        (Operations is null || (ReferenceEquals(SearchIndex, other.SearchIndex) && LocalUserId == other.LocalUserId &&
                                Delivery.SequenceEqual(other.Delivery)));
}

public enum DirectOperationKind
{
    Message = 1,
    Edit,
    Delete,
    Reaction,
    Read,
    MissedCall
}

internal sealed record DirectOperation(
    Guid OperationId,
    DirectOperationKind Kind,
    Guid MessageId,
    Guid AuthorId,
    string Value,
    DateTimeOffset CreatedUtc,
    bool ReactionPresent = true,
    long LogicalTime = 0,
    Guid? ReplyToMessageId = null,
    Guid[]? ReadIds = null);

internal sealed record DirectPlaintext(
    int Version,
    Guid InstanceId,
    Guid SenderId,
    Guid RecipientId,
    long SenderGeneration,
    long RecipientGeneration,
    DirectMessagePublicIdentity SenderIdentity,
    DirectMessagePublicIdentity RecipientIdentity,
    Guid FrameId,
    DirectOperation? Operation,
    string? Signal,
    Guid SenderInboxId,
    Guid RecipientInboxId,
    Guid ConversationUserId,
    Guid SenderDeviceId,
    string ProfilePublicKey,
    string DeviceSignature,
    Guid InvitationId = default,
    DirectSignalAction Action = DirectSignalAction.Signal);

internal sealed record DirectPeerSession(
    string State,
    long LocalGeneration,
    long PeerGeneration,
    int MessagesSent = 0,
    DateTimeOffset? LastUsedUtc = null,
    DateTimeOffset? CreatedUtc = null,
    Guid PeerInboxId = default);

internal sealed record DirectConversation(
    Guid PeerId,
    string DisplayName,
    bool Muted,
    bool Blocked,
    string? PeerProfileKey,
    string? PendingIdentity,
    string? VerifiedFingerprint,
    IReadOnlyList<DirectOperation> Operations,
    IReadOnlyDictionary<string, DirectPeerSession> Sessions,
    int Unread,
    IReadOnlyList<DirectMessageSavedFile>? Files = null,
    IReadOnlyDictionary<Guid, string>? SearchIndex = null,
    bool IsDeleted = false,
    IReadOnlyList<Guid>? ClearedMessageIds = null,
    IReadOnlyList<Guid>? ReadMessageIds = null,
    long MuteRevision = 0,
    Guid MuteDeviceId = default,
    bool SendReadReceipts = false)
{
    public static DirectConversation New(Guid peerId, string displayName) => new(peerId, displayName, false, false,
        null, null, null, [], new Dictionary<string, DirectPeerSession>(), 0);
}

internal sealed record DirectOutgoing(
    Guid PeerId,
    DirectOperation Operation,
    SendDirectMessageRequest Request,
    DateTimeOffset FirstAttemptUtc,
    DirectMessageDeliveryStatus Status = DirectMessageDeliveryStatus.Unknown,
    DateTimeOffset? ExpiresAtUtc = null,
    bool ResultUnknown = false,
    string? ExpectedPeerKey = null)
{
    internal bool IsMutation => Operation.Kind is DirectOperationKind.Edit or DirectOperationKind.Delete
        or DirectOperationKind.Reaction;
}

internal sealed record DirectAccepted(Guid SenderId, Guid EnvelopeId, DateTimeOffset ExpiresAtUtc);

internal sealed record DirectInboxState(
    Guid InboxId,
    long Generation,
    bool NeedsActivation,
    string ServerName,
    string? AccountState,
    DirectMessagePublicIdentity? Identity,
    DirectMessagePreKey? FallbackKey,
    IReadOnlyList<DirectMessagePreKey> PendingPreKeys,
    IReadOnlyDictionary<Guid, DirectConversation> Conversations,
    IReadOnlyList<DirectOutgoing> Outbox,
    IReadOnlyList<DirectAccepted> Accepted,
    string? ProfilePublicKey = null,
    IReadOnlyList<DirectOperation>? PendingCalls = null)
{
    public static DirectInboxState New(string serverName) => new(Guid.NewGuid(), 0, false, serverName,
        null, null, null, [], new Dictionary<Guid, DirectConversation>(), [], []);
}

internal sealed record DirectInboxFile(
    int Version,
    Guid InstanceId,
    Guid ProfileId,
    DirectInboxState State,
    Guid CheckpointId = default);

public sealed record DirectConversationOverview(
    DirectConversationKey Key,
    string DisplayName,
    string ServerName,
    bool Muted,
    bool Blocked,
    bool KeyChanged,
    bool KeyVerified,
    string? Emoji,
    int Unread,
    bool Connected,
    bool ActivationRequired)
{
    public string? FullFingerprint { get; init; }
    public bool SendReadReceipts { get; init; }
    public string Initials => DirectMessageInitials.FromDisplayName(DisplayName);
    public string UnreadLabel => Unread > 99 ? "99+" : Unread.ToString();
}

/// <summary>Builds Unicode-aware initials for direct-conversation participant labels.</summary>
internal static class DirectMessageInitials
{
    public static string FromDisplayName(string displayName)
    {
        var parts = displayName.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? "?"
            : string.Concat(parts.Take(2).Select(part => System.Globalization.StringInfo.GetNextTextElement(part)))
                .ToUpperInvariant();
    }
}

public sealed record DirectChatMessage(
    Guid Id,
    string Text,
    bool IsOwn,
    DateTimeOffset CreatedUtc,
    bool Edited,
    DirectMessageDeliveryStatus Delivery,
    IReadOnlyList<DirectChatReaction> Reactions,
    bool ResultUnknown,
    Guid? ReplyToMessageId = null,
    bool IsMissedCall = false,
    DirectOperationKind? Change = null,
    bool ChangePending = false);

public sealed record DirectChatReaction(string Emoji, int Count, bool Selected);

public sealed record DirectMessageArrival(DirectConversationKey Key, Guid MessageId, bool? NotificationTarget = null);

internal sealed record DirectFileNotification(DirectFileOverview Offer, string PeerName);

public sealed record DirectMessageSavedFile(
    Guid TransferId,
    string FileName,
    long FileSize,
    bool Incoming,
    DateTimeOffset SavedUtc,
    string? LocalPath,
    string? AcceptedDeviceName = null,
    DirectFileState Result = DirectFileState.Completed)
{
    public bool MissingOnDevice => Incoming && Result == DirectFileState.Completed && LocalPath is null;
}

public enum DirectFileState
{
    Offered,
    Waiting,
    Connecting,
    Transferring,
    Completed,
    Declined,
    Cancelled,
    Failed,
    AccessLost,
    StorageFull,
    FileInvalid
}

public sealed record DirectFileOverview(
    DirectConversationKey Conversation,
    Guid Id,
    string Name,
    long Size,
    long Bytes,
    bool Incoming,
    DirectFileState State)
{
    internal string? SourcePath { get; init; }
    public IReadOnlyList<DirectFileItemOverview> Files { get; init; } = [];
    public long BytesPerSecond { get; init; }
}

public sealed record DirectFileItemOverview(
    Guid Id, string Name, long Size, long Bytes, DirectFileState State, bool SkipRequested)
{
    internal string? SourcePath { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DirectInboxFile))]
[JsonSerializable(typeof(DirectInboxJournalEntry))]
[JsonSerializable(typeof(DirectPlaintext))]
[JsonSerializable(typeof(HistoryChange))]
[JsonSerializable(typeof(DirectMessageFileSignal))]
[JsonSerializable(typeof(DirectCallSignal))]
internal sealed partial class DirectMessageJsonContext : JsonSerializerContext;
