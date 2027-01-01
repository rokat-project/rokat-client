using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes transient quick notifications through the active server sessions and voice controls.</summary>
public sealed partial class MainWindowViewModel
{
    [ObservableProperty] public partial TextValue? QuickNotificationError { get; private set; }

    private async Task<bool> TryInviteToVoiceAsync(ServerContextEntry context, Guid recipientUserId,
        Guid voiceChannelId)
    {
        if (_lifetime.IsCancellationRequested || voiceChannelId == Guid.Empty ||
            context is not { IsConnected: true } ||
            recipientUserId == Guid.Empty || recipientUserId == context.UserId ||
            !Contexts.Contains(context)) return false;

        var serverContext = context.Context;
        if (ChatFor(serverContext) is not { } chat) return false;

        try
        {
            await chat.SendQuickNotificationAsync(new QuickNotificationRequest(recipientUserId, voiceChannelId),
                _lifetime.Token);
            return !_lifetime.IsCancellationRequested && context.IsConnected &&
                   ReferenceEquals(ChatFor(serverContext), chat);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "QuickNotificationSend");
            return false;
        }
    }

    internal async Task SendQuickVoiceInvitationAsync(ServerContextEntry context, Guid recipientUserId, Guid channelId)
    {
        var sent = await TryInviteToVoiceAsync(context, recipientUserId, channelId);
        if (!sent && !_lifetime.IsCancellationRequested && ReferenceEquals(ActiveContext, context))
            ShowQuickNotificationError("QuickNotificationSendFailed");
    }

    private async Task JoinQuickNotificationVoiceAsync(ServerContextEntry context, ServerContext serverContext,
        Guid channelId)
    {
        if (_lifetime.IsCancellationRequested) return;
        _shellMessenger.Send(new ShowDesktopWindowRequest());
        QuickNotificationError = null;
        if (Voice is null || !context.IsConnected || !ReferenceEquals(context.Context, serverContext) ||
            !Contexts.Contains(context) || ChatFor(serverContext) is not { } chat)
        {
            ShowQuickNotificationError("QuickNotificationJoinFailed");
            return;
        }
        var channel = chat.ServerChannels.FirstOrDefault(item => item.Id == channelId &&
            item is { Type: ChannelType.Voice, CanRead: true, IsArchived: false, IsAfk: false } &&
            item.Permissions.HasFlag(ChannelPermission.Connect));
        if (channel is null)
        {
            ShowQuickNotificationError("QuickNotificationJoinFailed");
            return;
        }

        try
        {
            if (!await TryLeaveWorkspaceAsync(() => context.IsConnected &&
                    ReferenceEquals(context.Context, serverContext))) return;
            SelectContext(context);
            await JoinVoiceChannelAsync(channel);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "QuickNotificationVoiceJoin");
            if (!_lifetime.IsCancellationRequested && ReferenceEquals(ActiveContext, context) &&
                context.IsConnected && ReferenceEquals(context.Context, serverContext))
                ShowQuickNotificationError("QuickNotificationJoinFailed");
        }
    }

    private void ShowQuickNotificationError(string resource)
    {
        QuickNotificationError = null;
        QuickNotificationError = TextValue.Resource(resource);
    }

    private void OnChatQuickNotificationReceived(Chat.TextChatViewModel chat, QuickNotificationReceived notification)
    {
        if (_lifetime.IsCancellationRequested || CurrentChatContext(chat) is not { } serverContext ||
            !chat.IsNotificationDevice || IsDoNotDisturb(chat.ContextKey) ||
            _notificationService is not DesktopNotificationService notifications) return;
        var context = Contexts.FirstOrDefault(entry => entry.IsConnected &&
            ReferenceEquals(entry.Context, serverContext));
        if (context is null) return;
        notifications.ShowQuickNotification(chat.ContextKey, serverContext.ServerName, notification,
            notification.VoiceChannelId is { } channelId
                ? () => JoinQuickNotificationVoiceAsync(context, serverContext, channelId)
                : null,
            chat.LifetimeToken);
    }
}
