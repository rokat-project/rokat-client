using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Shows self-timeout state and routes protected system alerts to the ordinary administration workspace.</summary>
public sealed partial class TextChatViewModel
{
    public bool IsMemberTimedOut => _coordinator.IsTimedOut;

    public bool CanViewAutoModJournal => HasAutoModAccess(_coordinator.ServerPermissions) && AutoModSettings.Enabled;

    public TextValue MemberTimeoutText => _coordinator.CurrentTimeout?.ExpiresAt is { } until && IsMemberTimedOut
        ? TextValue.Resource("MemberTimeoutYourUntil", until.ToLocalTime().ToString("g", Strings.Culture))
        : string.Empty;

    internal AutoModSettingsDto AutoModSettings => _coordinator.AutoModSettings;
    internal bool CanAddAutoModWord => CanViewAutoModJournal;

    internal void ApplyAutoModSettings(AutoModSettingsDto settings) => _coordinator.ApplyAutoModSettings(settings);

    partial void OnAdministrationPermissionsChanged(ChannelPermission oldValue, ChannelPermission newValue)
    {
        if (HasAutoModAccess(oldValue) != HasAutoModAccess(newValue)) RefreshAutoModActions();
        if (HasBotProposalAccess(oldValue) != HasBotProposalAccess(newValue)) RefreshBotProposals();
    }

    private static bool HasAutoModAccess(ChannelPermission permissions) =>
        permissions.HasFlag(ChannelPermission.ManageAutoMod | ChannelPermission.OpenAdminPanel);

    private void RefreshAutoModActions()
    {
        foreach (var message in Messages) message.RefreshAutoModActions();
        foreach (var message in HistoryRetention.Retained.Values) message.RefreshAutoModActions();
    }

    private void InitializeAutoModeration()
    {
        _coordinator.MemberTimeoutChanged += _ => Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            foreach (var property in new[]
                     {
                         nameof(IsMemberTimedOut), nameof(MemberTimeoutText), nameof(CanCompose),
                         nameof(ComposeStatusText), nameof(CanAttachFiles)
                     }) OnPropertyChanged(property);
            SendCommand.NotifyCanExecuteChanged();
            foreach (var message in Messages) message.RefreshModerationState();
            RefreshChatActions();
        });
        _coordinator.AutoModChanged += _ => Dispatcher.UIThread.Post(() =>
        {
            if (!_lifetimeToken.IsCancellationRequested)
                NavigationMessenger.Send(new AutoModNoticeReceived(MessageSource));
        });
        _coordinator.AutoModSettingsChanged += _ => Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            RefreshAutoModActions();
            OnPropertyChanged(nameof(AutoModSettings));
        });
    }

    internal void OpenAutoModEvent(Guid id)
    {
        if (!_lifetimeToken.IsCancellationRequested && id != Guid.Empty && CanViewAutoModJournal)
            NavigationMessenger.Send(new OpenAutoModEventRequest(MessageSource, id));
    }

    internal void OpenAutoModWord(string text)
    {
        if (!_lifetimeToken.IsCancellationRequested && CanAddAutoModWord && !string.IsNullOrWhiteSpace(text))
            NavigationMessenger.Send(new OpenAutoModWordRequest(MessageSource, text));
    }
}
