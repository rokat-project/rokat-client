namespace Rokat.Client.Core.Text;

/// <summary>Stores unsent drafts in memory, isolated by server profile and channel.</summary>
public sealed class TextDraftStore
{
    private readonly
        System.Collections.Concurrent.ConcurrentDictionary<(TextContextKey Context, Guid ChannelId), string> _drafts =
            new();

    public string? Get(TextContextKey context, Guid channelId)
    {
        return _drafts.GetValueOrDefault((context, channelId));
    }

    public void Set(TextContextKey context, Guid channelId, string? draft)
    {
        if (channelId == Guid.Empty) throw new ArgumentException("Channel id is required.", nameof(channelId));
        if (string.IsNullOrEmpty(draft)) _drafts.TryRemove((context, channelId), out _);
        else _drafts[(context, channelId)] = draft;
    }

    public void Clear(TextContextKey context, Guid channelId)
    {
        _drafts.TryRemove((context, channelId), out _);
    }
}
