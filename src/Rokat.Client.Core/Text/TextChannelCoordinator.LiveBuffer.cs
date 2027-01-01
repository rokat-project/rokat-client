using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Bounds live payload retention and recovers discarded events through replay or an authoritative snapshot.</summary>
public sealed partial class TextChannelCoordinator
{
    private const int MaximumBufferedChannelEvents = 128;
    private const int MaximumBufferedEvents = 1_024;
    private const long MaximumBufferedBytes = 4 * 1024 * 1024;
    private readonly Dictionary<Guid, LiveReplayRecovery> _liveReplays = [];
    private int _liveBufferCount;
    private long _liveBufferBytes;

    private void StartGapRecovery(Guid scope)
    {
        lock (_scopeGate)
        {
            if (!IsReadableChannel(scope) || !_recoveringScopes.Add(scope)) return;
            var generation = _connectionGeneration;
            var task = Task.Run(() => RecoverGapAsync(scope, generation));
            _gapRecoveryTasks.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (_scopeGate)
                {
                    _gapRecoveryTasks.Remove(completed);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void ResumeLiveRecovery()
    {
        lock (_scopeGate)
        {
            if (_disposed || _bootstrapping) return;
            Guid[] scopes;
            lock (_liveBufferGate)
            {
                if (_liveReplays.Count == 0) return;
                scopes = [.. _liveReplays.Keys];
            }

            foreach (var scope in scopes)
                if (!IsSnapshotLoading(scope))
                    StartGapRecovery(scope);
        }
    }

    private bool RequiresLiveRecovery(Guid scope)
    {
        lock (_liveBufferGate)
        {
            return _liveReplays.ContainsKey(scope);
        }
    }

    private void BufferLiveEvent(ChannelEventDto value)
    {
        lock (_liveBufferGate)
        {
            // Until recovery starts, one marker replaces every dropped payload.
            if (_liveReplays.TryGetValue(value.ScopeId, out var recovery) && !recovery.Loading)
            {
                recovery.ThroughSequence = Math.Max(recovery.ThroughSequence, value.ScopeSequence);
                return;
            }

            _liveBuffer.TryGetValue(value.ScopeId, out var pending);
            BufferedLiveEvent? previous = pending is not null &&
                                          pending.TryGetValue(value.ScopeSequence, out var stored)
                ? stored
                : null;
            var bytes = BufferedEventBytes(value);
            if ((pending?.Count ?? 0) + (previous.HasValue ? 0 : 1) > MaximumBufferedChannelEvents ||
                _liveBufferCount + (previous.HasValue ? 0 : 1) > MaximumBufferedEvents ||
                _liveBufferBytes - (previous?.Bytes ?? 0) + bytes > MaximumBufferedBytes)
            {
                var through = Math.Max(value.ScopeSequence,
                    Math.Max(recovery?.ThroughSequence ?? 0, pending?.Keys.LastOrDefault() ?? 0));
                ClearBufferedScope(value.ScopeId);
                _liveReplays[value.ScopeId] = new LiveReplayRecovery { ThroughSequence = through };
                return;
            }

            if (pending is null) _liveBuffer[value.ScopeId] = pending = new SortedDictionary<long, BufferedLiveEvent>();
            if (!previous.HasValue) _liveBufferCount++;
            _liveBufferBytes += bytes - (previous?.Bytes ?? 0);
            pending[value.ScopeSequence] = new BufferedLiveEvent(value, bytes);
        }
    }

    private ChannelEventDto? RemoveBufferedEvent(SortedDictionary<long, BufferedLiveEvent> pending, long sequence)
    {
        if (!pending.Remove(sequence, out var item)) return null;
        _liveBufferCount--;
        _liveBufferBytes -= item.Bytes;
        return item.Event;
    }

    private void ClearBufferedScope(Guid scope)
    {
        if (!_liveBuffer.Remove(scope, out var pending)) return;
        _liveBufferCount -= pending.Count;
        foreach (var item in pending.Values) _liveBufferBytes -= item.Bytes;
    }

    /// <summary>Applies contiguous events from one connection and returns whether an HTTP replay is needed.</summary>
    private bool DrainUntilReplayRequired(Guid scope, long generation)
    {
        while (true)
        {
            // Replacing the transport must not clear the buffer between claiming and applying an event.
            lock (_scopeGate)
            {
                if (generation != _connectionGeneration || !IsReadableChannel(scope) ||
                    _snapshotScopes.ContainsKey(scope) || Volatile.Read(ref _refreshRequested) != 0) return false;
                var current = _events.GetAppliedSequence(scope);
                if (RequiresLiveRecovery(scope) || _unread.GetEventSequence(scope) < current) return true;

                ChannelEventDto next;
                lock (_liveBufferGate)
                {
                    if (!_liveBuffer.TryGetValue(scope, out var pending) || pending.Count == 0) return false;
                    var sequence = pending.First().Key;
                    if (sequence > current + 1) return true;
                    next = RemoveBufferedEvent(pending, sequence)!;
                    if (pending.Count == 0) _liveBuffer.Remove(scope);
                }

                if (next.ScopeSequence <= current)
                {
                    if (ApplyLateSnapshotCreate(next)) ChannelChanged?.Invoke(this, scope);
                    continue;
                }

                if (!_events.TryApply(next)) continue;
                ApplyChannelView(next);
                if (next.Type == ChannelEventType.ForumChanged) ApplyForumActivity(next, false);
                else if (next.Message is { } message)
                    _unread.Apply(message, next.ScopeSequence, next.Type == ChannelEventType.MessageCreated);
                _unread.Advance(scope, next.ScopeSequence);
                PublishHistoryChanged(scope);
            }
        }
    }

    private void ResetLiveBuffer()
    {
        lock (_liveBufferGate)
        {
            _liveBuffer.Clear();
            _liveReplays.Clear();
            _liveBufferCount = 0;
            _liveBufferBytes = 0;
        }
    }

    private long BufferedGapBoundary(Guid scope)
    {
        lock (_liveBufferGate)
        {
            return _liveBuffer.TryGetValue(scope, out var pending) && pending.Count != 0
                ? pending.Keys.First() - 1
                : 0;
        }
    }

    private long BeginLiveRecovery(Guid scope)
    {
        lock (_liveBufferGate)
        {
            if (!_liveReplays.TryGetValue(scope, out var recovery)) return 0;
            recovery.Loading = true;
            return recovery.ThroughSequence;
        }
    }

    private void RequireRecoveredBoundary(Guid scope, long through)
    {
        // Compare the boundary known before the request. A concurrent overflow
        // can legitimately require another pass, but an old missing event cannot.
        lock (_scopeGate)
        {
            if (IsReadableChannel(scope) && (_events.GetAppliedSequence(scope) < through ||
                                             _unread.GetEventSequence(scope) < through))
                throw new AppApiException(AppApiError.InvalidResponse);
        }
    }

    private void CompleteLiveRecovery(Guid scope)
    {
        // Replay applies every retained create/edit/delete in order, preserving
        // unread identities. The existing SnapshotRequired path handles retention.
        lock (_scopeGate)
            lock (_liveBufferGate)
            {
                if (!_liveReplays.TryGetValue(scope, out var recovery)) return;
                if (_events.GetAppliedSequence(scope) >= recovery.ThroughSequence) _liveReplays.Remove(scope);
                else recovery.Loading = false;
            }
    }

    private static long BufferedEventBytes(ChannelEventDto value)
    {
        // Conservative managed-payload budget, including collection entries and
        // UTF-16 text. It deliberately overcounts shared objects without serializing.
        var bytes = 256L + Text(value.Channel?.Name) + Text(value.Reaction?.Emoji);
        if (value.ForumMessageMentions is not null) bytes += 48;
        if (value.Message is not { } message) return bytes;
        bytes += 384 + Text(message.AuthorDisplayName) + Text(message.Content) + Attachments(message.Attachments);
        if (message.ReplyPreview is { } reply)
            bytes += 128 + Text(reply.AuthorDisplayName) + Text(reply.Content) + Attachments(reply.Attachments);
        if (message.Reactions is { } reactions)
            bytes += reactions.Sum(static reaction => 64 + Text(reaction.Emoji));
        if (message.Poll is not { } poll) return bytes;

        bytes += 256 + Text(poll.Question) + poll.MyOptionIds.Count * 32L;
        return bytes + poll.Options.Sum(static option => 96 + Text(option.Text));

        static long Text(string? text)
        {
            return text is null ? 0 : 32L + text.Length * 2L;
        }

        static long Attachments(IReadOnlyList<FileAttachmentDto>? items)
        {
            return items?.Sum(static item => 192 + Text(item.FileName) + Text(item.ContentType)) ?? 0;
        }
    }

    private readonly record struct BufferedLiveEvent(ChannelEventDto Event, long Bytes);

    /// <summary>Retains only the event boundary that replay or a snapshot must cover after payloads were dropped.</summary>
    private sealed class LiveReplayRecovery
    {
        public bool Loading { get; set; }
        public long ThroughSequence { get; set; }
    }
}
