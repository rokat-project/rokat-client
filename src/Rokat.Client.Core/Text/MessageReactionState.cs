namespace Rokat.Client.Core.Text;

/// <summary>Merges personalized snapshots with newer per-emoji counts and independently ordered own participation.</summary>
internal sealed class MessageReactionState
{
    private long _snapshotSequence = -1;
    private IReadOnlyList<ReactionSummaryDto>? _snapshot;
    private readonly Dictionary<string, ReactionChange> _changes = new(StringComparer.Ordinal);

    public ReactionStateSnapshot Capture()
    {
        return new ReactionStateSnapshot(_snapshotSequence, _snapshot,
            _changes.ToDictionary(pair => pair.Key,
                pair => new ReactionChangeSnapshot(pair.Value.Sequence, pair.Value.Count, pair.Value.OwnSequence,
                    pair.Value.IsMine),
                StringComparer.Ordinal));
    }

    public static MessageReactionState Restore(ReactionStateSnapshot snapshot)
    {
        var result = new MessageReactionState { _snapshotSequence = snapshot.Sequence, _snapshot = snapshot.Reactions };
        foreach (var (emoji, change) in snapshot.Changes)
            result._changes[emoji] =
                new ReactionChange(change.Sequence, change.Count, change.OwnSequence, change.IsMine);
        return result;
    }

    public void ApplySnapshot(IReadOnlyList<ReactionSummaryDto> reactions, long sequence)
    {
        if (sequence < _snapshotSequence || (sequence == _snapshotSequence && _snapshot is not null)) return;
        _snapshotSequence = sequence;
        _snapshot = (ReactionSummaryDto[])[.. reactions];
        foreach (var pair in _changes.ToArray())
            if (pair.Value.Sequence <= sequence) _changes.Remove(pair.Key);
            else if (pair.Value.OwnSequence <= sequence)
                _changes[pair.Key] = pair.Value with { OwnSequence = 0, IsMine = null };
    }

    public void ApplyEvent(ReactionEventDto reaction, long sequence, bool added, Guid userId)
    {
        if (sequence <= _snapshotSequence) return;
        var previous = _changes.GetValueOrDefault(reaction.Emoji);
        if (previous is not null && sequence <= previous.Sequence) return;
        var own = reaction.UserId == userId;
        _changes[reaction.Emoji] = new ReactionChange(sequence, reaction.Count,
            own ? sequence : previous?.OwnSequence ?? 0, own ? added : previous?.IsMine);
    }

    public IReadOnlyList<ReactionSummaryDto> Project(IReadOnlyList<ReactionSummaryDto>? fallback)
    {
        var aggregate = (_snapshot ?? fallback ?? []).ToDictionary(item => item.Emoji, StringComparer.Ordinal);
        foreach (var pair in _changes)
            if (pair.Value.Count == 0) aggregate.Remove(pair.Key);
            else
                aggregate[pair.Key] = new ReactionSummaryDto(pair.Key, pair.Value.Count,
                    pair.Value.IsMine ?? aggregate.GetValueOrDefault(pair.Key)?.IsMine ?? false);

        return (ReactionSummaryDto[])[.. aggregate.Values.OrderBy(item => item.Emoji, StringComparer.Ordinal)];
    }

    private sealed record ReactionChange(long Sequence, int Count, long OwnSequence, bool? IsMine);
}

internal sealed record ReactionStateSnapshot(
    long Sequence,
    IReadOnlyList<ReactionSummaryDto>? Reactions,
    Dictionary<string, ReactionChangeSnapshot> Changes);

internal sealed record ReactionChangeSnapshot(long Sequence, int Count, long OwnSequence, bool? IsMine);
