using System.Collections.ObjectModel;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Models.Video;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Keeps one artwork owner per saved server and reads badges from the matching profile's chat.</summary>
internal sealed class ServerNavigationList(Func<Uri, CancellationToken, Task<ServerInfoResponse>> readInfo) : IDisposable
{
    public ObservableCollection<ServerNavigationItem> Items { get; } = [];

    public void Sync(IReadOnlyCollection<ServerContextEntry> entries)
    {
        var missing = entries.ToHashSet();
        foreach (var item in Items.ToArray())
        {
            if (missing.Remove(item.Entry)) continue;
            item.Dispose();
            Items.Remove(item);
        }

        foreach (var entry in entries)
            if (missing.Remove(entry)) Items.Add(new ServerNavigationItem(entry, readInfo));
    }

    public void RefreshBadges(IReadOnlyDictionary<TextContextKey, TextChatViewModel> chats)
    {
        foreach (var item in Items)
        {
            var entry = item.Entry;
            item.UnreadCount = entry.UserId != Guid.Empty &&
                chats.TryGetValue(new TextContextKey(entry.InstanceId, entry.UserId), out var chat)
                ? chat.TotalUnreadCount : 0;
        }
    }

    public void Dispose()
    {
        foreach (var item in Items) item.Dispose();
    }
}
