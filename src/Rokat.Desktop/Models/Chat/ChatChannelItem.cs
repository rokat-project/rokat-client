using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Controls.Administration;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Displays a channel in a hierarchy while retaining the server's immutable summary.</summary>
public sealed partial class ChatChannelItem(ChannelSummary summary, int depth, long unreadCount) : ObservableObject
{
    public ChannelSummary Summary { get; } = summary;
    public int Depth { get; } = depth;

    public TextValue DisplayName => Name + (IsArchived
        ? TextValue.Raw(" {0}", TextValue.Resource("Archived"))
        : string.Empty);

    public string Name => Summary.Name;
    public bool HasCustomIcon => ChannelIconCatalog.TryGetKind(Summary.IconKey, out _);

    public bool IsCategory => Summary.Type == ChannelType.Category;
    public bool IsTextChannel => Summary.Type is ChannelType.Text or ChannelType.Forum;

    public bool IsSelectable =>
        (Summary.Type is ChannelType.Text or ChannelType.Forum or ChannelType.ForumPost || Summary.IsTemporary) &&
        Summary.CanRead;

    public bool IsArchived => Summary.IsArchived;

    [ObservableProperty]
    public partial bool NotificationsOff { get; private set; }

    internal void SetNotificationsOff(bool value) => NotificationsOff = value;

    [ObservableProperty]
    public partial bool IsCurrent { get; private set; }

    internal void SetCurrent(bool value)
    {
        IsCurrent = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread), nameof(UnreadBadgeText))]
    public partial long UnreadCount { get; set; } = unreadCount;

    public bool HasUnread => UnreadCount > 0;

    public TextValue UnreadBadgeText => UnreadCount > 99 ? TextValue.Raw("{0}+", 99) : TextValue.Number(UnreadCount);
}
