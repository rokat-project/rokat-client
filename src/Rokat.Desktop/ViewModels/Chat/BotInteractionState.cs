using System.Collections.ObjectModel;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the connection scoped index of bot attempts and their private timeline rows.</summary>
internal sealed class BotInteractionState
{
    private readonly Dictionary<Guid, BotChatAttempt> _attempts = [];
    private readonly Dictionary<Guid, ChatMessageItem> _rows = [];
    private readonly Dictionary<Guid, DateTimeOffset> _anchors = [];
    private readonly HashSet<Guid> _dismissedReplies = [];
    private readonly Dictionary<Guid, long> _replyVersions = [];

    public IReadOnlyDictionary<Guid, BotChatAttempt> Attempts => _attempts;
    public IReadOnlyDictionary<Guid, ChatMessageItem> Rows => _rows;
    public ObservableCollection<BotPrivateMessageItem> PrivateMessages { get; } = [];

    public void AddAttempt(BotChatAttempt attempt, DateTimeOffset anchor)
    {
        _attempts.Add(attempt.RequestId, attempt);
        _rows.Add(attempt.RequestId, attempt.Row);
        _anchors[attempt.RequestId] = anchor;
    }

    public bool AcceptReply(Guid id, long version)
    {
        if (_dismissedReplies.Contains(id) || _replyVersions.GetValueOrDefault(id) > version) return false;
        _replyVersions[id] = version;
        return true;
    }

    public void SetReplyRow(Guid id, ChatMessageItem row, DateTimeOffset anchor, BotPrivateMessageItem item)
    {
        _rows[id] = row;
        _anchors[id] = anchor;
        var previous = PrivateMessages.FirstOrDefault(x => x.SourceId == id);
        if (previous is null) PrivateMessages.Add(item);
        else PrivateMessages[PrivateMessages.IndexOf(previous)] = item;
    }

    public DateTimeOffset Order(Guid id, DateTimeOffset fallback) => _anchors.GetValueOrDefault(id, fallback);

    public void RemoveReply(Guid id)
    {
        _rows.Remove(id);
        _anchors.Remove(id);
        var item = PrivateMessages.FirstOrDefault(x => x.SourceId == id);
        if (item is not null) PrivateMessages.Remove(item);
    }

    public void DismissReply(Guid id)
    {
        _dismissedReplies.Add(id);
        RemoveReply(id);
    }

    public void RemoveAttempt(BotChatAttempt attempt)
    {
        _attempts.Remove(attempt.RequestId);
        _rows.Remove(attempt.RequestId);
        _anchors.Remove(attempt.RequestId);
        foreach (var id in attempt.ReplyIds)
        {
            RemoveReply(id);
            _replyVersions.Remove(id);
            _dismissedReplies.Remove(id);
        }
    }

    public void ClearReplyHistory()
    {
        _dismissedReplies.Clear();
        _replyVersions.Clear();
    }
}
