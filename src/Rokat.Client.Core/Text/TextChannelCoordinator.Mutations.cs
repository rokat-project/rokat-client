namespace Rokat.Client.Core.Text;

/// <summary>Projects pending message changes over confirmed snapshots and serializes reaction intentions per message.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly Dictionary<Guid, PendingContentChange> _contentChanges = [];
    private readonly Dictionary<Guid, PendingReactionChanges> _reactionChanges = [];
    // A transport reconnect preserves commands. Revocation and database rollback retire the channel projection.
    private readonly HashSet<(Guid ChannelId, Guid RequestId)> _pendingReactionRequests = [];
    private readonly Dictionary<Guid, ProjectedMessages> _projections = [];
    private long _projectionRevision;

    private IReadOnlyList<MessageDto> ProjectMessages(Guid channelId)
    {
        lock (_scopeGate)
        {
            if (!IsReadableChannel(channelId)) return [];
            var source = GetHistoryMessageSource(channelId);
            if (_projections.TryGetValue(channelId, out var cached) && ReferenceEquals(cached.Source, source) &&
                cached.Revision == _projectionRevision) return cached.Messages;
            if (_contentChanges.Values.All(change => !(change.ChannelId == channelId)) &&
                _reactionChanges.Values.All(change => !(change.ChannelId == channelId)))
            {
                _projections.Remove(channelId);
                return source;
            }

            var projected = source.Select(ProjectMessage).ToArray();
            _projections[channelId] = new ProjectedMessages(source, _projectionRevision, projected);
            return projected;
        }
    }

    /// <summary>Returns an authorized hot snapshot for an off-window editor without restoring archived bodies on the UI thread.</summary>
    public MessageDto? GetMessageSnapshot(Guid channelId, Guid messageId) =>
        ReadMessageSnapshot(channelId, messageId, includeArchive: false);

    /// <summary>Rechecks a file source after navigation, including messages evicted from memory.</summary>
    public Task<MessageDto?> GetStoredMessageSnapshotAsync(Guid channelId, Guid messageId, CancellationToken token)
    {
        var hot = GetMessageSnapshot(channelId, messageId);
        return hot is null
            ? Task.Run(() => ReadMessageSnapshot(channelId, messageId, includeArchive: true), token)
            : Task.FromResult<MessageDto?>(hot);
    }

    private MessageDto? ReadMessageSnapshot(Guid channelId, Guid messageId, bool includeArchive)
    {
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || !IsReadableChannel(channelId)) return null;
            var message = includeArchive ? _events.GetMessage(channelId, messageId)
                : _events.GetMaterializedMessage(channelId, messageId);
            return message is null ? null : ProjectMessage(message);
        }
    }

    private MessageDto ProjectMessage(MessageDto message)
    {
        var result = message;
        if (!message.IsDeleted && _contentChanges.TryGetValue(message.MessageId, out var change))
            result = message with
            {
                Content = change.Deleted ? null : change.Content,
                ProfileMentions = null,
                IsDeleted = change.Deleted,
                EditedAt = change.Deleted ? message.EditedAt : change.EditedAt
            };
        if (result.IsDeleted)
        {
            result = result with { Reactions = [], Attachments = [], ReplyPreview = null, ProfileMentions = null };
        }
        else if (_reactionChanges.TryGetValue(message.MessageId, out var reactions))
        {
            var summaries = (message.Reactions ?? []).ToDictionary(item => item.Emoji, StringComparer.Ordinal);
            foreach (var (emoji, desired) in reactions.Desired)
            {
                var current = summaries.GetValueOrDefault(emoji) ?? new ReactionSummaryDto(emoji, 0, false);
                var count = Math.Max(0, current.Count + (desired ? 1 : 0) - (current.IsMine ? 1 : 0));
                if (count == 0) summaries.Remove(emoji);
                else summaries[emoji] = current with { Count = count, IsMine = desired };
            }

            result = result with
            {
                Reactions = (ReactionSummaryDto[])[.. summaries.Values.OrderBy(item => item.Emoji, StringComparer.Ordinal)]
            };
        }

        if (result.ReplyPreview is { } preview && _contentChanges.TryGetValue(preview.MessageId, out var replyChange) &&
            replyChange.Deleted)
            result = result with { ReplyPreview = TextEventApplier.RedactReplyPreview(preview) };
        return result;
    }

    private PendingContentChange BeginContentChange(Guid channelId, Guid messageId, string? content, bool deleted)
    {
        lock (_scopeGate)
        {
            RequireMutableMessage(channelId, messageId);
            if (_contentChanges.ContainsKey(messageId))
                throw new InvalidOperationException("The message is already being changed.");
            var change = new PendingContentChange(channelId, content, deleted, _timeProvider.GetUtcNow());
            _contentChanges[messageId] = change;
            _projectionRevision++;
            ChannelChanged?.Invoke(this, channelId);
            return change;
        }
    }

    private void EndContentChange(Guid channelId, Guid messageId, PendingContentChange owner)
    {
        lock (_scopeGate)
        {
            if (!_contentChanges.TryGetValue(messageId, out var current) || !ReferenceEquals(current, owner)) return;
            _contentChanges.Remove(messageId);
            _projectionRevision++;
            ChannelChanged?.Invoke(this, channelId);
        }
    }

    /// <summary>Immediately toggles the projected reaction and sends the latest desired state through one worker.</summary>
    public Task ToggleReactionAsync(Guid channelId, Guid messageId, string emoji)
    {
        lock (_scopeGate)
        {
            var message = RequireMutableMessage(channelId, messageId);
            if (!TextReactionPolicy.IsValidEmoji(emoji))
                throw new ArgumentException("A valid emoji sequence is required.", nameof(emoji));
            if (!_reactionChanges.TryGetValue(messageId, out var changes))
                _reactionChanges[messageId] = changes = new PendingReactionChanges(channelId);
            var desired = changes.Desired.TryGetValue(emoji, out var pending)
                ? pending
                : message.Reactions?.FirstOrDefault(item => item.Emoji == emoji)?.IsMine == true;
            changes.Desired[emoji] = !desired;
            _projectionRevision++;
            ChannelChanged?.Invoke(this, channelId);
            return changes.Worker ??= Task.Run(() => SendReactionChangesAsync(channelId, messageId, changes));
        }
    }

    private async Task SendReactionChangesAsync(Guid channelId, Guid messageId, PendingReactionChanges owner)
    {
        try
        {
            while (true)
            {
                string emoji;
                bool desired;
                long version;
                lock (_scopeGate)
                {
                    if (!_reactionChanges.TryGetValue(messageId, out var current) ||
                        !ReferenceEquals(current, owner)) return;
                    var message = RequireMutableMessage(channelId, messageId);
                    foreach (var pair in owner.Desired.ToArray())
                        if (message.Reactions?.FirstOrDefault(item => item.Emoji == pair.Key)?.IsMine == true ==
                            pair.Value)
                            owner.Desired.Remove(pair.Key);
                    if (owner.Desired.Count == 0)
                    {
                        _reactionChanges.Remove(messageId);
                        _projectionRevision++;
                        ChannelChanged?.Invoke(this, channelId);
                        return;
                    }

                    (emoji, desired) = owner.Desired.First();
                    version = message.Version;
                }

                await ChangeReactionAsync(channelId, messageId, emoji, version, desired, _lifetime.Token, owner)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_scopeGate)
            {
                if (_reactionChanges.TryGetValue(messageId, out var current) && ReferenceEquals(current, owner))
                {
                    _reactionChanges.Remove(messageId);
                    _projectionRevision++;
                    ChannelChanged?.Invoke(this, channelId);
                }
            }
        }
    }

    private MessageDto RequireMutableMessage(Guid channelId, Guid messageId)
    {
        ThrowIfDisposed();
        if (!IsReadableChannel(channelId)) throw new InvalidOperationException("The channel is unavailable.");
        return _events.GetMessage(channelId, messageId) is { IsDeleted: false } message
            ? message
            : throw new InvalidOperationException("The message is unavailable.");
    }

    private sealed record PendingContentChange(Guid ChannelId, string? Content, bool Deleted, DateTimeOffset EditedAt);

    private sealed record ProjectedMessages(
        IReadOnlyList<MessageDto> Source,
        long Revision,
        IReadOnlyList<MessageDto> Messages);

    /// <summary>Keeps the last requested reaction state while one message worker owns network delivery.</summary>
    private sealed class PendingReactionChanges(Guid channelId)
    {
        public Guid ChannelId { get; } = channelId;
        public Dictionary<string, bool> Desired { get; } = new(StringComparer.Ordinal);
        public Task? Worker { get; set; }
    }
}
