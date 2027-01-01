namespace Rokat.Client.Core.Text;

/// <summary>Owns one immutable message command and its local send/retry lifecycle until server confirmation.</summary>
internal sealed class OutgoingMessage
{
    private OutgoingMessage(TextOutgoingItem snapshot)
    {
        Snapshot = snapshot;
    }

    public TextOutgoingItem Snapshot { get; }

    public static OutgoingMessage Create(TextContextKey context, Guid channelId, Guid clientMessageId,
        string? content, Guid? replyToMessageId, IReadOnlyList<Guid>? attachmentIds,
        long order, DateTimeOffset createdAt, ReplyPreviewDto? replyPreview)
    {
        if (channelId == Guid.Empty) throw new ArgumentException("Channel id is required.", nameof(channelId));
        if (clientMessageId == Guid.Empty)
            throw new ArgumentException("Message id is required.", nameof(clientMessageId));
        var attachments = attachmentIds?.ToArray() ?? [];
        if (attachments.Any(id => id == Guid.Empty) || attachments.Distinct().Count() != attachments.Length)
            throw new ArgumentException("Attachment identifiers must be unique and non-empty.", nameof(attachmentIds));
        if (string.IsNullOrWhiteSpace(content) && attachments.Length == 0)
            throw new ArgumentException("Content or attachments are required.", nameof(content));
        if (content?.Length > TextCompositionPolicy.MaximumContentLength)
            throw new ArgumentOutOfRangeException(nameof(content), "Message content exceeds the limit.");
        if (attachments.Length > FileUploadPolicyDto.MaximumAttachmentsPerMessage)
            throw new ArgumentException("No more than 10 attachments are allowed.", nameof(attachmentIds));
        if (replyToMessageId == Guid.Empty)
            throw new ArgumentException("Reply target is invalid.", nameof(replyToMessageId));
        return new OutgoingMessage(new TextOutgoingItem(context, channelId, clientMessageId, content ?? string.Empty,
            TextOutgoingState.Queued,
            replyToMessageId, Array.AsReadOnly(attachments), order, createdAt, replyPreview)
        {
            RequestId = Guid.NewGuid()
        });
    }

    public bool HasSameCommand(OutgoingMessage other)
    {
        return Snapshot.Context == other.Snapshot.Context && Snapshot.ChannelId == other.Snapshot.ChannelId &&
               Snapshot.Content == other.Snapshot.Content &&
               Snapshot.ReplyToMessageId == other.Snapshot.ReplyToMessageId &&
               (Snapshot.AttachmentIds ?? []).SequenceEqual(other.Snapshot.AttachmentIds ?? []);
    }

    public OutgoingMessage? BeginSending()
    {
        return Snapshot.State == TextOutgoingState.Queued
            ? ClearFailureAndSetState(TextOutgoingState.Sending)
            : null;
    }

    public OutgoingMessage Fail(string? failureCode, string? explanation = null,
        DateTimeOffset? restrictedUntil = null)
    {
        return new OutgoingMessage(Snapshot with
        {
            State = TextOutgoingState.Failed,
            FailureCode = failureCode,
            FailureExplanation = explanation,
            RestrictedUntil = restrictedUntil
        });
    }

    public OutgoingMessage? Retry()
    {
        return Snapshot.State == TextOutgoingState.Failed
            ? ClearFailureAndSetState(TextOutgoingState.Queued)
            : null;
    }

    public bool CanDiscard => Snapshot.State == TextOutgoingState.Failed;

    public OutgoingMessage? ClearReplyPreview() =>
        Snapshot.ReplyPreview is null ? null : new OutgoingMessage(Snapshot with { ReplyPreview = null });

    public OutgoingMessage? RefreshReply(MessageDto source)
    {
        if (Snapshot.ReplyToMessageId != source.MessageId) return null;
        var updated = Snapshot.ReplyPreview is { } preview
            ? TextEventApplier.RefreshReplyPreview(preview, source)
            : new ReplyPreviewDto(source.MessageId, source.AuthorId, source.AuthorDisplayName, source.AuthorAvatarVersion,
                source.IsDeleted ? null : source.Content, source.IsDeleted, false,
                source.IsDeleted ? null : source.Attachments, source.IsBot, source.IsWebhook)
            {
                SourceVersion = source.Version
            };
        return updated == Snapshot.ReplyPreview ? null : new OutgoingMessage(Snapshot with { ReplyPreview = updated });
    }

    private OutgoingMessage ClearFailureAndSetState(TextOutgoingState state)
    {
        return new OutgoingMessage(Snapshot with
        {
            State = state,
            FailureCode = null,
            FailureExplanation = null,
            RestrictedUntil = null
        });
    }
}
