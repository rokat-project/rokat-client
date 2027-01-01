using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents one message match with its server channel and a navigation action.</summary>
public sealed partial class MessageSearchItem(MessageSearchHit hit, Func<MessageSearchHit, Task> open)
{
    public MessageSearchHit Hit => hit;
    public string Channel => "# " + hit.ChannelName;
    public string Author => hit.AuthorDisplayName;
    public string Preview => hit.Preview;
    public bool IsArchived => hit.IsArchived;
    public bool HasAttachments => hit.HasAttachments;
    public TextValue CreatedAt => TextValue.Date(hit.CreatedAt.ToLocalTime(), "FullDateTimePattern");

    [RelayCommand]
    private Task OpenAsync()
    {
        return open(hit);
    }
}
