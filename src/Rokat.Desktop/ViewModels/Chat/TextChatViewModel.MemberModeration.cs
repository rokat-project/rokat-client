using Rokat.Client.Core.Text;
using Rokat.Contracts;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Forwards private moderation notices received by this server session to the desktop shell.</summary>
public sealed partial class TextChatViewModel
{
    private void OnMemberModerationNoticeReceived(TextChannelCoordinator coordinator,
        MemberModerationNotice notice)
    {
        if (!ReferenceEquals(coordinator, _coordinator)) return;
        MemberModerationNoticeReceived?.Invoke(this, notice);
    }
}
