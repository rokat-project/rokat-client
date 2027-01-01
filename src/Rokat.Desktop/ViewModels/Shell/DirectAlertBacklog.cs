using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Retains bounded personal alerts until their profile notification policy is available.</summary>
internal sealed class DirectAlertBacklog
{
    private const int Capacity = 64;
    private readonly Dictionary<DirectConversationKey, DirectMessageArrival> _messages = [];
    private readonly HashSet<DirectConversationKey> _files = [];

    public void Enqueue(DirectMessageArrival message)
    {
        if (_messages.Count >= Capacity && !_messages.ContainsKey(message.Key)) _messages.Remove(_messages.Keys.First());
        _messages[message.Key] = message;
    }

    public void EnqueueFile(DirectConversationKey key)
    {
        if (_files.Count >= Capacity && !_files.Contains(key)) _files.Remove(_files.First());
        _files.Add(key);
    }

    public (DirectMessageArrival[] Messages, DirectConversationKey[] Files) TakeFor(TextContextKey profile)
    {
        var keys = _messages.Keys.Where(Matches).ToArray();
        var messages = keys.Select(key => _messages[key]).ToArray();
        var files = _files.Where(Matches).ToArray();
        foreach (var key in keys) _messages.Remove(key);
        foreach (var key in files) _files.Remove(key);
        return (messages, files);

        bool Matches(DirectConversationKey key) => key.InstanceId == profile.InstanceId && key.ProfileId == profile.ProfileId;
    }

    public void Clear()
    {
        _messages.Clear();
        _files.Clear();
    }
}
