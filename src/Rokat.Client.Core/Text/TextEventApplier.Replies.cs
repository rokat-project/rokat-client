namespace Rokat.Client.Core.Text;

/// <summary>Tracks quoted source revisions independently of the messages that quote them.</summary>
public sealed partial class TextEventApplier
{
    private readonly Dictionary<Guid, Dictionary<Guid, long>> _deletedMessages = [];

    private static ReplyPreviewDto? MergeReplyPreview(ReplyPreviewDto? current, ReplyPreviewDto? incoming)
    {
        if (incoming is null) return current;
        if (current is null || current.MessageId != incoming.MessageId) return incoming;
        if (current.IsUnavailable) return current;
        if (incoming.IsUnavailable) return incoming;
        if (current.IsDeleted != incoming.IsDeleted) return current.IsDeleted ? current : incoming;
        return current.SourceVersion > incoming.SourceVersion ? current : incoming;
    }

    private void RememberDeletion(MessageDto source)
    {
        if (!_deletedMessages.TryGetValue(source.ChannelId, out var deleted))
            _deletedMessages[source.ChannelId] = deleted = [];
        deleted[source.MessageId] = source.Version;
    }

    private void RefreshReplyPreviews(MessageDto source)
    {
        if (source.IsDeleted) RememberDeletion(source);
        if (!_messages.TryGetValue(source.ChannelId, out var messages)) return;
        foreach (var message in messages.Values.Where(item => item.ReplyPreview?.MessageId == source.MessageId)
                     .ToArray())
        {
            var preview = RefreshReplyPreview(message.ReplyPreview!, source);
            if (preview != message.ReplyPreview) messages[message.Sequence] = message with { ReplyPreview = preview };
        }
    }

    private MessageDto RefreshKnownReply(MessageDto message, bool includeArchive = true)
    {
        if (message.ReplyPreview is not { } preview) return message;
        if (message.IsDeleted) return message with { ReplyPreview = null };
        if (preview.IsUnavailable) return message;
        ReplyPreviewDto updated;
        if (_deletedMessages.TryGetValue(message.ChannelId, out var deleted) &&
            deleted.TryGetValue(preview.MessageId, out var version))
        {
            updated = RedactReplyPreview(preview, version);
        }
        else
        {
            if (preview.IsDeleted) return message;
            // Inspect only the immediate source. Following its own quote would recurse through the thread.
            var source = FindMaterializedMessage(message.ChannelId, preview.MessageId);
            if (source is null && includeArchive)
                source = _archive.Read(message.ChannelId, preview.MessageId, preview.SourceVersion)?.Message;
            if (source is null) return message;
            updated = RefreshReplyPreview(preview, source);
        }
        return updated == preview ? message : message with { ReplyPreview = updated };
    }

    internal static ReplyPreviewDto RefreshReplyPreview(ReplyPreviewDto preview, MessageDto source)
    {
        if (source.MessageId != preview.MessageId || preview.IsUnavailable) return preview;
        if (source.IsDeleted) return RedactReplyPreview(preview, source.Version);
        if (preview.IsDeleted || source.Version <= preview.SourceVersion) return preview;
        return preview with
        {
            Content = source.Content,
            Attachments = source.Attachments,
            SourceVersion = source.Version
        };
    }

    internal static ReplyPreviewDto RedactReplyPreview(ReplyPreviewDto preview, long version = 0)
    {
        if (preview.IsUnavailable) return preview;
        return preview with
        {
            Content = null,
            Attachments = [],
            IsDeleted = true,
            SourceVersion = Math.Max(version, preview.SourceVersion)
        };
    }
}
