using Rokat.Client.Core.Files;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Owns one independently retryable chat interaction for the lifetime of a server connection.</summary>
internal sealed class BotChatAttempt
{
    public required Guid RequestId { get; init; }
    public required Guid ChannelId { get; init; }
    public required Guid InstallationId { get; init; }
    public required ChatMessageItem Row { get; init; }
    public required CancellationTokenSource Lifetime { get; init; }
    public HashSet<Guid> ReplyIds { get; } = [];
    public BotInteractionRequest? Command { get; set; }
    public BotComponentInvokeRequest? Callback { get; init; }
    public BotInteractionSubmitRequest? Submission { get; init; }
    public Guid? ParentInteractionId { get; init; }
    public Guid? PresentationSourceId { get; init; }
    public BotInteractionDto? Interaction { get; set; }
    public long RefreshSequence { get; set; }
    public long SnapshotSequence { get; set; }
    public long LastSuccessfulRefresh { get; set; }
    public IReadOnlyList<FileAttachmentDraft> Files { get; set; } = [];
    public BotInteractionCancelRequest? CancellationRequest { get; set; }
    public bool Cancelling { get; set; }
    public DateTimeOffset? RetryNotBefore { get; set; }
    public bool Sending { get; set; }
    public bool Observing { get; set; }
    public bool Dismissed { get; set; }
}
