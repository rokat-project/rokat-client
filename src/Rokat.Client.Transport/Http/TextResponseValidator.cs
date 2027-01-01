using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Validates message identities, history cursors and replay ordering before they reach client state.</summary>
internal static class TextResponseValidator
{
    internal static void ValidateHistoryResponse(HistoryResponse response, Guid channelId, long? after = null)
    {
        var next = after.HasValue ? response.NextAfter : response.NextBefore;
        if (response.Messages is null || response.CurrentSequence < 0 || next is <= 0 ||
            (after.HasValue ? response.NextBefore.HasValue : response.NextAfter.HasValue) ||
            (response.HasMore && !next.HasValue) || (!response.HasMore && next.HasValue))
            throw new AppApiException(AppApiError.InvalidResponse);

        var previousSequence = after ?? 0;
        foreach (var message in response.Messages)
        {
            ValidateMessage(message, channelId);
            if (message.Sequence <= previousSequence) throw new AppApiException(AppApiError.InvalidResponse);
            previousSequence = message.Sequence;
        }

        if (response is { HasMore: true, Messages.Count: 0 } ||
            after.HasValue && response.HasMore && response.NextAfter != previousSequence ||
            after.HasValue && response.Messages.Count > 0 && response.CurrentSequence < previousSequence)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    internal static void ValidateEventReplayResponse(EventReplayResponse response, Guid channelId, long after)
    {
        if (response.Events is null || response.CurrentSequence < after ||
            (response.HasMore && (!response.NextAfter.HasValue || response.Events.Count == 0)) ||
            response is { HasMore: false, NextAfter: not null })
            throw new AppApiException(AppApiError.InvalidResponse);

        long previousSequence = 0;
        foreach (var @event in response.Events)
        {
            if (@event is null || @event.EventId == Guid.Empty || @event.ScopeId == Guid.Empty ||
                @event.ScopeId != channelId || !Enum.IsDefined(@event.Type) || @event.ScopeSequence < 1 ||
                @event.ScopeSequence <= previousSequence || @event.ScopeSequence <= after)
                throw new AppApiException(AppApiError.InvalidResponse);

            switch (@event.Type)
            {
                case ChannelEventType.MessageCreated:
                    ValidateMessage(@event.Message, channelId);
                    break;
                case ChannelEventType.ReactionAdded:
                case ChannelEventType.ReactionRemoved:
                    if (!TextReactionPolicy.IsValidEvent(@event.Reaction))
                        throw new AppApiException(AppApiError.InvalidResponse);
                    break;
                case ChannelEventType.MessageEdited or ChannelEventType.MessageDeleted
                    or ChannelEventType.ChannelChanged or ChannelEventType.Typing
                    or ChannelEventType.PermissionChanged or ChannelEventType.SubscriptionChanged
                    or ChannelEventType.PollChanged or ChannelEventType.PinsChanged or ChannelEventType.ForumChanged:
                    // These events need only the common replay envelope checks here.
                    break;
            }

            previousSequence = @event.ScopeSequence;
        }

        if (response.HasMore && response.NextAfter != previousSequence ||
            response.Events.Count > 0 && response.CurrentSequence < previousSequence)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    internal static void ValidateSendResult(SendMessageResult? result, SendMessageRequest request)
    {
        if (result?.Message is not { } message || message.ClientMessageId != request.ClientMessageId)
            throw new AppApiException(AppApiError.InvalidResponse);
        ValidateMessage(message, request.ChannelId);
    }

    internal static void ValidateMessage(MessageDto? message, Guid expectedChannelId, Guid? expectedMessageId = null)
    {
        if (message is null || expectedChannelId == Guid.Empty || message.MessageId == Guid.Empty ||
            message.ChannelId != expectedChannelId ||
            (expectedMessageId.HasValue && message.MessageId != expectedMessageId.Value) ||
            message.Sequence <= 0 || message.AuthorId == Guid.Empty ||
            string.IsNullOrWhiteSpace(message.AuthorDisplayName) ||
            message.AuthorDisplayName.Length > 128 || message.Version < 1 || message.ClientMessageId == Guid.Empty ||
            message.CreatedAt <= DateTimeOffset.UnixEpoch ||
            (message.EditedAt is not null && message.EditedAt < message.CreatedAt) ||
            (!message.IsDeleted && string.IsNullOrWhiteSpace(message.Content) &&
             (message.Attachments is null || message.Attachments.Count == 0)) ||
            (message.ReplyPreview is { } preview && (preview.MessageId == Guid.Empty ||
                                                    preview is { Content: not null } and ({ IsUnavailable: true } or { IsDeleted: true }))))
            throw new AppApiException(AppApiError.InvalidResponse);
        if (message.Reactions is not { } reactions) return;

        var emojis = new HashSet<string>(StringComparer.Ordinal);
        if (reactions.Any(reaction => !TextReactionPolicy.IsValidSummary(reaction) || !emojis.Add(reaction.Emoji)))
            throw new AppApiException(AppApiError.InvalidResponse);
    }
}
