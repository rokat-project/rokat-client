using Rokat.Client.Application.DirectMessages;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Retains drafts and reply targets separately for each conversation.</summary>
internal sealed class DirectMessageDrafts
{
    private readonly Dictionary<DirectConversationKey, Draft> _drafts = [];
    private long _revision;

    public void Save(DirectConversationKey key, string text)
    {
        var current = _drafts.GetValueOrDefault(key);
        if ((current.Text ?? string.Empty) == text) return;
        Update(key, text, current.Reply);
    }

    public string Read(DirectConversationKey key) => _drafts.GetValueOrDefault(key).Text ?? string.Empty;
    public long Revision(DirectConversationKey key) => _drafts.GetValueOrDefault(key).Revision;
    public Guid? ReplyTo(DirectConversationKey key) => _drafts.GetValueOrDefault(key).Reply;
    public void SetReply(DirectConversationKey key, Guid reply)
    {
        Update(key, Read(key), reply);
    }

    public void ClearReply(DirectConversationKey key)
    {
        if (ReplyTo(key) is not null) Update(key, Read(key), null);
    }

    private void Update(DirectConversationKey key, string text, Guid? reply)
    {
        if (text.Length == 0 && reply is null)
        {
            Remove(key);
            return;
        }
        _drafts[key] = new Draft(text, reply, ++_revision);
    }

    public bool ClearSubmissionIfCurrent(DirectConversationKey key, long revision)
    {
        if (!_drafts.TryGetValue(key, out var draft) || draft.Revision != revision) return false;
        Remove(key);
        return true;
    }

    public void Remove(DirectConversationKey key)
    {
        _drafts.Remove(key);
    }

    private readonly record struct Draft(string Text, Guid? Reply, long Revision);
}
