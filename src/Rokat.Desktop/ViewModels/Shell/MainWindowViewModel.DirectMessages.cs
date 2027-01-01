using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes direct conversations and personal notifications through the desktop shell.</summary>
public sealed partial class MainWindowViewModel
{
    private DirectMessageService? _directMessageService;
    private Func<bool>? _directMessageWindowForeground;
    private DirectAlertSession? _directAlerts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDirectMessagesEntry))]
    public partial Chat.DirectMessagesViewModel? DirectMessages { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChannelConversation), nameof(ShowVoiceRoomWorkspace),
        nameof(ShowWelcomeWorkspace), nameof(ShowWorkspaceIllustration), nameof(ShowNewsWorkspace),
        nameof(ShowDirectMessagesWorkspace), nameof(ShowServerSetup), nameof(IsNewsSelected), nameof(NewsToggleText))]
    public partial bool IsDirectMessagesOpen { get; private set; }

    public bool ShowDirectMessagesEntry => DirectMessages is not null;
    public bool ShowDirectMessagesWorkspace => IsDirectMessagesOpen && !IsFullPageOpen;
    public bool ShowChannelConversation => !IsFullPageOpen && SelectedVoiceRoom is null && !IsDirectMessagesOpen && !IsNewsOpen;

    internal void ConfigureDirectMessages(DirectMessageService service)
    {
        _directMessageService = service;
        DeviceSettings?.SetDirectMessages(service);
        var messages = new Chat.DirectMessagesViewModel(service, _lifetime.Token, _logger) { UnsavedChanges = UnsavedChanges };
        DirectMessages = messages;
        foreach (var (key, chat) in _chats) messages.SetAvatarDirectory(key, chat.MemberDirectory);
        messages.InitializeCalls(Voice?.Video, () =>
        {
            if (Voice is { } voice) voice.Muted = !voice.Muted;
        }, () => Voice?.Muted == true, key => OpenDirectConversationAsync(messages, key));
        if (Voice is not null) Voice.PropertyChanged += OnCallVoiceChanged;
        _directAlerts = new DirectAlertSession(service, messages, _notificationService, _chats,
            IsDoNotDisturb, key => OpenDirectConversationAsync(messages, key), _logger, _lifetime.Token)
        {
            IsForeground = _directMessageWindowForeground
        };
        _directAlerts.Start(_notificationSound);
    }

    internal void SetDirectMessageWindowForeground(Func<bool>? value)
    {
        _directMessageWindowForeground = value;
        _directAlerts?.IsForeground = value;
    }

    internal void OnDirectMessageWindowVisibilityChanged() => _directAlerts?.RefreshCallNotification();

    internal void OnDirectMessageWindowActivated()
    {
        if (DirectMessages is { Selected: { } selection } model && model.IsViewingConversation(selection.Key))
            _ = model.MarkReadAsync(selection.Key);
    }

    [RelayCommand]
    private void ToggleDirectMessages()
    {
        if (DirectMessages is null || DeferSettingsExit(ToggleDirectMessages)) return;
        if (ShowDirectMessagesWorkspace)
        {
            ReturnToServer();
            return;
        }

        IsDirectMessagesOpen = true;
        CurrentPage = WorkspacePage.Main;
        CloseProfileCard();
    }

    partial void OnIsDirectMessagesOpenChanged(bool value)
    {
        if (value) InvalidateContentLinkNavigation();
        else if (CardSession.HasConversation) CloseProfileCard();
        if (!IsFullPageOpen) DirectMessages?.SetVisible(value);
    }

    private void CloseDirectMessagesWorkspace()
    {
        if (IsDirectMessagesOpen) IsDirectMessagesOpen = false;
        else DirectMessages?.CancelNavigation();
    }

    internal async Task OpenDirectMessagesAsync(ServerContext context, Guid userId, string name,
        Func<bool>? isAdministrationRowCurrent = null)
    {
        if (DirectMessages is not { } messages || ActiveContext is not { } active || !ContextIsCurrent()) return;
        CloseProfileCard();
        var opened = await messages.OpenAsync(context, userId, name, ContextIsCurrent, ConfirmNavigationAsync).ConfigureAwait(true);
        if (!opened || _lifetime.IsCancellationRequested || !ContextIsCurrent()) return;
        LeaveAdministration();
        IsDirectMessagesOpen = true;
        CurrentPage = WorkspacePage.Main;

        bool ContextIsCurrent() => ReferenceEquals(ActiveContext, active) && active.IsConnected &&
                                   ReferenceEquals(active.Context, context) && isAdministrationRowCurrent?.Invoke() != false;
    }

    private async Task AttachDirectMessagesAsync(ServerContext context)
    {
        if (_directMessageService is not { } service) return;
        try { await service.AttachAsync(context, _lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { _logger.WriteSafeFailure(exception, "DirectMessageProfileLoad"); }
    }

    private void ApplyDirectAlertPolicy(Chat.TextChatViewModel chat)
    {
        var key = chat.ContextKey;
        var silent = IsDoNotDisturb(key);
        if (_notificationService is DesktopNotificationService notifications)
            notifications.ApplyDevicePolicy(key, chat.IsNotificationDevice && !silent,
                DirectInvitationDevicePolicy.ShouldAlert(chat.DeviceNotificationMode, silent, true));

        _directAlerts?.Flush(key);
    }

    private async Task OpenDirectConversationAsync(Chat.DirectMessagesViewModel model, DirectConversationKey key)
    {
        _shellMessenger.Send(new ShowDesktopWindowRequest());
        var selected = await model.SelectAsync(key, ConfirmNavigationAsync).ConfigureAwait(true);
        if (!selected || _lifetime.IsCancellationRequested || model.Selected?.Key != key) return;
        LeaveAdministration();
        CloseProfileCard();
        IsDirectMessagesOpen = true;
        CurrentPage = WorkspacePage.Main;
    }

    private void OnCallVoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModels.Voice.VoiceViewModel.Muted))
            DirectMessages?.RefreshCallMute();
    }

    private async Task StopDirectMessagesAsync()
    {
        if (_directMessageService is not { } service) return;
        _directMessageService = null;
        if (Voice is not null) Voice.PropertyChanged -= OnCallVoiceChanged;
        _directAlerts?.Dispose();
        _directAlerts = null;
        DirectMessages?.Dispose();
        try { await service.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { _logger.WriteSafeFailure(exception, "DirectMessageCleanup"); }
    }
}
