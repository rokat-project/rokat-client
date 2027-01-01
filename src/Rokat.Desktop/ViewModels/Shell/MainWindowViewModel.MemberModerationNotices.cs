using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Contracts;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Shows private moderation notices received by any connected server profile.</summary>
public sealed partial class MainWindowViewModel
{
    private void OnChatMemberModerationNoticeReceived(Chat.TextChatViewModel chat,
        MemberModerationNotice notice)
    {
        if (_lifetime.IsCancellationRequested || notice.Actions.Count == 0) return;

        Voice?.RefreshAfterModeration(chat.SessionContext);
        var actions = notice.Actions.Select(FormatModerationAction)
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal).ToArray();
        if (actions.Length == 0) return;

        if (_notificationService is DesktopNotificationService notifications)
            notifications.ShowMemberModerationNotice(chat.ContextKey, chat.ServerName,
                notice.ChannelName, string.Join(Environment.NewLine, actions));

        if (_notificationSound is not null)
            _ = PlayModerationNoticeSoundAsync(_notificationSound);
    }

    private async Task PlayModerationNoticeSoundAsync(IEventSoundPlayer player)
    {
        try
        {
            await player.PlayNotificationAsync(AppSound.Moderation, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "MemberModerationNoticeSound");
        }
    }

    private static string FormatModerationAction(MemberModerationNoticeKind action)
    {
        var key = action switch
        {
            MemberModerationNoticeKind.MicrophoneDisabled => "MemberNoticeMicrophoneDisabled",
            MemberModerationNoticeKind.MicrophoneEnabled => "MemberNoticeMicrophoneEnabled",
            MemberModerationNoticeKind.CameraBlocked => "MemberNoticeCameraBlocked",
            MemberModerationNoticeKind.CameraAllowed => "MemberNoticeCameraAllowed",
            MemberModerationNoticeKind.ScreenBlocked => "MemberNoticeScreenBlocked",
            MemberModerationNoticeKind.ScreenAllowed => "MemberNoticeScreenAllowed",
            MemberModerationNoticeKind.VoiceEntryBlocked => "MemberNoticeVoiceEntryBlocked",
            MemberModerationNoticeKind.VoiceEntryAllowed => "MemberNoticeVoiceEntryAllowed",
            MemberModerationNoticeKind.VoiceDisconnected => "MemberNoticeVoiceDisconnected",
            MemberModerationNoticeKind.VoiceMoved => "MemberNoticeVoiceMoved",
            MemberModerationNoticeKind.TimeoutApplied => "MemberNoticeTimeoutApplied",
            MemberModerationNoticeKind.TimeoutLifted => "MemberNoticeTimeoutLifted",
            MemberModerationNoticeKind.ServerKicked => "MemberNoticeServerKicked",
            MemberModerationNoticeKind.ServerBanned => "MemberNoticeServerBanned",
            MemberModerationNoticeKind.ServerBanLifted => "MemberNoticeServerBanLifted",
            MemberModerationNoticeKind.ProfileRemoved => "MemberNoticeProfileRemoved",
            _ => string.Empty
        };

        return key.Length == 0 ? string.Empty : Strings.Get(key);
    }
}
