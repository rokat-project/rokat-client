namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Suppresses message notifications without changing unread tracking or ongoing media playback.</summary>
public sealed partial class TextChatViewModel
{
    private volatile bool _doNotDisturb;

    public void SetDoNotDisturb(bool enabled)
    {
        _doNotDisturb = enabled;
        _coordinator.SetDoNotDisturb(enabled);
        RefreshNotificationUnreadCount();
    }
}
