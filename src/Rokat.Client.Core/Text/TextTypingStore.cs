namespace Rokat.Client.Core.Text;

/// <summary>Stores transient typing indicators in memory and expires stale entries.</summary>
public sealed class TextTypingStore
{
    private readonly Dictionary<(Guid ChannelId, Guid UserId), TextTypingIndicator> _indicators = new();
    private readonly Lock _gate = new();

    public void Set(Guid channelId, Guid userId, string displayName, DateTimeOffset expiresAt, bool isTyping)
    {
        if (channelId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Channel and user are required.");
        lock (_gate)
        {
            if (isTyping) _indicators[(channelId, userId)] = new TextTypingIndicator(displayName, expiresAt);
            else _indicators.Remove((channelId, userId));
        }
    }

    public IReadOnlyList<TextTypingIndicator> Get(Guid channelId, DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            return (TextTypingIndicator[])[.. _indicators.Where(pair => pair.Key.ChannelId == channelId).Select(pair => pair.Value)];
        }
    }

    private void Prune(DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var key in _indicators.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key)
                         .ToArray())
                _indicators.Remove(key);
        }
    }

    public void Clear(Guid channelId)
    {
        lock (_gate)
        {
            foreach (var key in _indicators.Keys.Where(key => key.ChannelId == channelId).ToArray())
                _indicators.Remove(key);
        }
    }
}

public sealed record TextTypingIndicator(string DisplayName, DateTimeOffset ExpiresAt);
