using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Notifications;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes a permission request to the installation on its originating server and profile.</summary>
public sealed partial class MainWindowViewModel
{
    private void OnBotProposalSnapshotChanged(TextChatViewModel chat, IReadOnlyList<BotInstallationDto> installations)
    {
        if (ReferenceEquals(Chat, chat) && ReferenceEquals(ActiveContext, _adminSession?.Owner) &&
            _adminSession?.ProfileId == chat.ContextKey.ProfileId)
            Administration?.ApplyBotProposalSnapshot(installations);
    }

    private void OnBotProposalReceived(TextChatViewModel chat, BotInstallationDto bot, CancellationToken token)
    {
        if (_notificationService is not DesktopNotificationService notifications ||
            bot.ProposedManifestHash is not { } hash || !chat.CanReviewBotProposals) return;
        var id = bot.Id;
        notifications.ShowBotProposal(chat.ContextKey, chat.ServerName, bot.DisplayName, id,
            () => OpenBotProposalAsync(chat, id, hash, token), token);
    }

    private async Task OpenBotProposalAsync(TextChatViewModel chat, Guid id, string hash, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || _lifetime.IsCancellationRequested || !chat.CanReviewBotProposals ||
                CurrentChatContext(chat) is not { } context) return;
            var entry = Contexts.FirstOrDefault(item => item.IsConnected && ReferenceEquals(item.Context, context));
            if (entry is null) return;

            _shellMessenger.Send(new ShowDesktopWindowRequest());
            if (UnsavedChanges.IsOpen) return;
            if (!ReferenceEquals(entry, ActiveContext) && AdministrationTarget is not null)
            {
                ShowBotProposalFallback(chat);
                return;
            }
            if ((IsSettingsOpen || !ReferenceEquals(entry, ActiveContext)) &&
                !await TryLeaveWorkspaceAsync(() => !token.IsCancellationRequested && chat.CanReviewBotProposals &&
                    ReferenceEquals(CurrentChatContext(chat), context))) return;
            SelectContext(entry);
            if (!ReferenceEquals(Chat, chat) || !CanOpenAdministration) return;
            OpenAdministration();
            if (!IsAdministrationOpen || Administration is not { } admin || _adminSession is not { } lifetime)
            {
                ShowBotProposalFallback(chat);
                return;
            }
            var revision = _administrationOpenRevision;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            await WaitForAdministrationWorkspaceAsync(admin, () => admin.IsBusy, linked.Token);
            if (IsCurrent() && !await admin.OpenBotProposalAsync(id, hash, IsCurrent) && IsCurrent())
                ShowBotProposalFallback(chat);

            bool IsCurrent() => !linked.IsCancellationRequested && IsAdministrationOpen &&
                revision == _administrationOpenRevision && ReferenceEquals(Administration, admin) &&
                ReferenceEquals(Chat, chat) && chat.CanReviewBotProposals && admin.Client.CanOpenSection("integrations");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "OpenBotProposal");
            if (!token.IsCancellationRequested) ShowBotProposalFallback(chat);
        }
    }

    private void ShowBotProposalFallback(TextChatViewModel chat)
    {
        QuickNotificationError = null;
        QuickNotificationError = TextValue.Resource("BotProposalNavigationFailed", chat.ServerName);
    }
}
