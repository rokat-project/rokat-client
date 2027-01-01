using Rokat.Client.Core.Text;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reconciles message rows, history boundaries and avatar scopes.</summary>
public sealed partial class TextChatViewModel
{
    private readonly HashSet<(Guid MessageId, string DisplayName)> _supersededMessageAuthorNames = [];
    private readonly Queue<(Guid MessageId, string DisplayName)> _supersededMessageAuthorNameOrder = new();
    private readonly int _supersededMessageAuthorNameLimit;
    private IReadOnlyDictionary<Guid, string> _messageAuthorNames = new Dictionary<Guid, string>();

    private void RefreshMessages()
    {
        if (_clearingDataCache) return;
        OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(IsInitialHistoryLoading));
        OnPropertyChanged(nameof(HasMoreHistory));
        OnPropertyChanged(nameof(HasNewerHistory));
        Composer.SetChannel(SelectedChat is { CanRead: true } chat ? chat.Id : null);
        RefreshChatActions();
        RefreshAttachmentSends();
        if (SelectedChat is not { } channel || !_coordinator.IsChannelReadable(channel.Id))
        {
            CancelMessageDelete();
            // Clear the projection when the selected channel is no longer readable.
            _messageSnapshot = null;
            _messageAvatarSnapshot = null;
            _messageChannelId = null;
            ReplyTarget = null;
            ClearRetainedHistoryRows();
            if (Messages.Count != 0) Messages.Clear();
            RefreshMessageAvatarScope();
            OnPropertyChanged(nameof(CanCompose));
            SendCommand.NotifyCanExecuteChanged();
            return;
        }

        // Clear rows on a channel switch and preserve active editors during a refresh.
        if (_messageChannelId != channel.Id)
        {
            CancelMessageDelete();
            _messageSnapshot = null;
            _messageAvatarSnapshot = null;
            _messageChannelId = channel.Id;
            ReplyTarget = null;
            ClearRetainedHistoryRows();
            if (Messages.Count != 0) Messages.Clear();
        }

        RefreshRetainedHistoryRows(channel.Id);
        var messages = _coordinator.GetMessages(channel.Id);
        if (!_coordinator.HasInitialHistory(channel.Id) && channel.CanRead) return;
        var outgoing = _coordinator.GetOutgoing(channel.Id);
        var presentationUnchanged = _messagePermissions == Permissions && _messageArchived == channel.IsArchived &&
                                    ReferenceEquals(_messageProfileSession, ProfileSession);
        var outgoingUnchanged = outgoing.SequenceEqual(_outgoingSnapshot);
        if (ReferenceEquals(_messageSnapshot, messages) && presentationUnchanged && outgoingUnchanged) return;
        var previousSnapshot = _messageSnapshot;
        _outgoingSnapshot = outgoing;
        _messageSnapshot = messages;
        _messagePermissions = Permissions;
        _messageArchived = channel.IsArchived;
        _messageProfileSession = ProfileSession;
        MessagesUpdating?.Invoke(this, EventArgs.Empty);
        try
        {
            var hasTransientBotRows = BotTransientRows.Values.Any(x => x.Message.ChannelId == channel.Id);
            var appended = !hasTransientBotRows && HistoryRetention.Retained.Count == 0 && presentationUnchanged &&
                           outgoingUnchanged &&
                           outgoing.Count == 0 && TryAppendMessages(previousSnapshot, messages, channel);
            var prepended = !hasTransientBotRows && !appended && HistoryRetention.Retained.Count == 0 &&
                            presentationUnchanged &&
                            outgoingUnchanged && TryPrependHistory(previousSnapshot, messages, channel);
            if (!appended && !prepended)
            {
                var previous = Messages.ToDictionary(x => (x.Message.AuthorId, x.Message.ClientMessageId));
                foreach (var pair in HistoryRetention.Retained) previous.TryAdd(pair.Key, pair.Value);
                var desired = new List<Models.Chat.ChatMessageItem>(messages.Count + outgoing.Count);
                var confirmedIds = messages.Select(message => (message.AuthorId, message.ClientMessageId)).ToHashSet();
                var pending = outgoing.Where(item => !confirmedIds.Contains((UserId, item.ClientMessageId))).ToArray();
                var pendingById = pending.ToDictionary(item => (UserId, item.ClientMessageId));
                var timeline = ProjectMessageTimeline(messages, pending, channel);
                DateOnly? previousDay = null;
                RefreshMessageAvatarScope(messages);
                foreach (var message in timeline)
                {
                    var messageDay = DateOnly.FromDateTime(message.CreatedAt.ToLocalTime().DateTime);
                    var showDaySeparator = previousDay is null || previousDay.Value != messageDay;
                    var identity = (message.AuthorId, message.ClientMessageId);
                    if (previous.TryGetValue(identity, out var item) &&
                        item.Archived == channel.IsArchived)
                    {
                        item.UpdatePermissions(Permissions);
                        item.SetProfileSession(ProfileSession);
                        if (item.NeedsUpdate(message)) item.Update(message);
                        item.UpdateDaySeparator(showDaySeparator, messageDay);
                        desired.Add(item);
                    }
                    else
                    {
                        item = CreateMessageRow(message, channel);
                        item.UpdateDaySeparator(showDaySeparator, messageDay);
                        desired.Add(item);
                    }

                    item.SetOutgoing(pendingById.GetValueOrDefault(identity), RetryOutgoingMessage,
                        DiscardOutgoingMessage);
                    previousDay = messageDay;
                }

                if (ReplyTarget is { } replyTarget)
                    ReplyTarget = desired.FirstOrDefault(item =>
                                      item.Message.MessageId == replyTarget.Message.MessageId && item.CanRetainDraftReply) ??
                                  (replyTarget.CanRetainDraftReply ? replyTarget : null);
                foreach (var item in desired)
                    HistoryRetention.Retained.Remove((item.Message.AuthorId, item.Message.ClientMessageId));
                var desiredItems = desired.ToHashSet();
                for (var index = Messages.Count - 1; index >= 0;)
                {
                    if (desiredItems.Contains(Messages[index]))
                    {
                        index--;
                        continue;
                    }

                    var end = index;
                    while (index >= 0 && !desiredItems.Contains(Messages[index]))
                    {
                        RetainProtectedHistoryRow(Messages[index]);
                        index--;
                    }

                    Messages.RemoveRange(index + 1, end - index);
                }

                var currentItems = Messages.ToHashSet();
                for (var index = 0; index < desired.Count;)
                {
                    var item = desired[index];
                    if (index < Messages.Count && ReferenceEquals(Messages[index], item))
                    {
                        index++;
                        continue;
                    }

                    if (currentItems.Contains(item))
                    {
                        Messages.Move(Messages.IndexOf(item), index);
                        index++;
                    }
                    else
                    {
                        var first = index;
                        do
                        {
                            currentItems.Add(desired[index++]);
                        } while (index < desired.Count && !currentItems.Contains(desired[index]));

                        Messages.InsertRange(first, desired.GetRange(first, index - first));
                    }
                }
            }
        }
        finally
        {
            if (PendingMessageDelete is { } pending && !IsCurrentDelete(pending)) CancelMessageDelete();
            RefreshBotOperationPresentation();
            MessagesUpdated?.Invoke(this, EventArgs.Empty);
        }

        OnPropertyChanged(nameof(CanCompose));
        SendCommand.NotifyCanExecuteChanged();
    }

    private IEnumerable<MessageDto> ProjectMessageTimeline(IReadOnlyList<MessageDto> messages,
        IReadOnlyList<TextOutgoingItem> pending, ChannelSummary channel)
    {
        var botRows = GetBotTimeline(channel.Id).OrderBy(BotTimelineOrder).ToArray();
        var botIndex = 0;
        // Server sequence owns confirmed history. Bot replies keep their existing timestamp
        // anchors without letting those timestamps reorder ordinary server messages.
        foreach (var message in messages)
        {
            while (botIndex < botRows.Length && BotTimelineOrder(botRows[botIndex]) < message.CreatedAt)
                yield return botRows[botIndex++];
            yield return message;
        }

        while (botIndex < botRows.Length) yield return botRows[botIndex++];
        // Client timestamps cannot be compared to server timestamps: a pending send
        // belongs at the local tail in queue order, even when the server clock is ahead.
        foreach (var item in pending)
            yield return new MessageDto(item.ClientMessageId, channel.Id, 0, UserId,
                ProfileSession?.Profile?.DisplayName ?? SessionContext.DisplayName,
                item.Content, item.CreatedAt, null, 0, false, item.ClientMessageId,
                ProfileSession?.Profile?.AvatarVersion ?? 0, item.ReplyPreview,
                UseMarkdown: CanUseMarkdown);
    }

    private Models.Chat.ChatMessageItem CreateMessageRow(MessageDto message, ChannelSummary channel)
    {
        if (BotTransientRows.TryGetValue(message.MessageId, out var transient)) return transient;
        var item = new Models.Chat.ChatMessageItem(message, UserId, Permissions, channel.IsArchived, SaveEditAsync, RequestMessageDeleteAsync,
            BeginReply, ToggleReactionAsync, ProfileSession)
        {
            HistoryActivityChanged = HistoryRetention.OnActivityChanged,
            RequestCancelEdit = RequestCancelMessageEdit
        };
        if (_supersededMessageAuthorNames.Contains((message.MessageId, message.AuthorDisplayName)))
            item.SetCurrentAuthorDisplayName(_messageAuthorNames.GetValueOrDefault(message.AuthorId));
        item.ConfigureChatFeatures(this);
        return item;
    }

    private void RefreshMessageAuthorNames()
    {
        var previousNames = _messageAuthorNames;
        var currentNames = MemberDirectory.DisplayNames;
        _messageAuthorNames = currentNames;
        foreach (var row in Messages.Concat(HistoryRetention.Retained.Values))
        {
            var message = row.Message;
            var displayName = currentNames.GetValueOrDefault(message.AuthorId);
            if (displayName == previousNames.GetValueOrDefault(message.AuthorId)) continue;
            row.SetCurrentAuthorDisplayName(displayName);
            // Metadata updates can replace a cached DTO without changing its original author name.
            if (displayName is null || displayName == message.AuthorDisplayName || message.Kind == MessageKind.AutoModAlert) continue;

            var name = (message.MessageId, message.AuthorDisplayName);
            if (!_supersededMessageAuthorNames.Add(name)) continue;
            _supersededMessageAuthorNameOrder.Enqueue(name);
            if (_supersededMessageAuthorNameOrder.Count > _supersededMessageAuthorNameLimit)
                _supersededMessageAuthorNames.Remove(_supersededMessageAuthorNameOrder.Dequeue());
        }
    }

    private bool TryPrependHistory(IReadOnlyList<MessageDto>? previousSnapshot, IReadOnlyList<MessageDto> messages,
        ChannelSummary channel)
    {
        if (!TimelineRange.Matches(previousSnapshot, messages, Messages, prepend: true)) return false;

        var prefixCount = messages.Count - previousSnapshot.Count;
        var prefix = new List<Models.Chat.ChatMessageItem>(prefixCount);
        DateOnly? previousDay = null;
        RefreshMessageAvatarScope(messages);
        for (var index = 0; index < prefixCount; index++)
        {
            var message = messages[index];
            var messageDay = DateOnly.FromDateTime(message.CreatedAt.ToLocalTime().DateTime);
            var item = CreateMessageRow(message, channel);
            item.UpdateDaySeparator(previousDay is null || previousDay.Value != messageDay, messageDay);
            prefix.Add(item);
            previousDay = messageDay;
        }

        var firstExisting = Messages.FirstOrDefault(item => !item.IsOutgoing);
        var firstExistingDay = firstExisting is null
            ? (DateOnly?)null
            : DateOnly.FromDateTime(firstExisting.Message.CreatedAt.ToLocalTime().DateTime);
        Messages.InsertRange(0, prefix);
        if (firstExisting is not null && previousDay is { } lastPrefixDay && firstExistingDay is { } existingDay)
            firstExisting.UpdateDaySeparator(existingDay != lastPrefixDay, existingDay);
        return true;
    }

    private bool TryAppendMessages(IReadOnlyList<MessageDto>? previousSnapshot, IReadOnlyList<MessageDto> messages,
        ChannelSummary channel)
    {
        if (!TimelineRange.Matches(previousSnapshot, messages, Messages, prepend: false)) return false;

        var appended = new List<Models.Chat.ChatMessageItem>(messages.Count - previousSnapshot.Count);
        var previousDay = Messages.LastOrDefault() is { } last
            ? DateOnly.FromDateTime(last.Message.CreatedAt.ToLocalTime().DateTime)
            : (DateOnly?)null;
        for (var index = previousSnapshot.Count; index < messages.Count; index++)
        {
            var message = messages[index];
            var messageDay = DateOnly.FromDateTime(message.CreatedAt.ToLocalTime().DateTime);
            var item = CreateMessageRow(message, channel);
            item.UpdateDaySeparator(previousDay is null || previousDay.Value != messageDay, messageDay);
            appended.Add(item);
            previousDay = messageDay;
        }

        if (ProfileSession is { } profileSession &&
            ReferenceEquals(_messageAvatarSnapshot, previousSnapshot) &&
            ReferenceEquals(_messageAvatarProfileSession, profileSession))
        {
            profileSession.AppendScope(GetMessageAvatarScope(), appended.Select(item => item.Message)
                .Where(message => message.AuthorAvatarVersion > 0)
                .Select(message => new AvatarReference(message.AuthorId, message.AuthorAvatarVersion, true)));
            _messageAvatarSnapshot = messages;
        }
        else
        {
            RefreshMessageAvatarScope(messages);
        }

        Messages.InsertRange(Messages.Count, appended);
        return true;
    }

    private string GetMessageAvatarScope()
    {
        return $"chat:{ContextKey.InstanceId:D}";
    }

    private void RefreshMessageAvatarScope(IReadOnlyList<MessageDto>? messages = null)
    {
        if (ProfileSession is null) return;
        messages ??= _messageSnapshot ?? (MessageDto[])[.. Messages.Select(item => item.Message)];
        if (ReferenceEquals(_messageAvatarSnapshot, messages) &&
            ReferenceEquals(_messageAvatarProfileSession, ProfileSession)) return;
        var references = messages
            .Where(message => message.AuthorAvatarVersion > 0)
            .Select(message => new AvatarReference(message.AuthorId, message.AuthorAvatarVersion, true));
        ProfileSession.ReplaceScope(GetMessageAvatarScope(), references);
        _messageAvatarSnapshot = messages;
        _messageAvatarProfileSession = ProfileSession;
    }
}
