using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the active profile's administration workspace and editors opened from users and channels.</summary>
public sealed partial class MainWindowViewModel
{
    private AdministrationSession? _adminSession;
    private AdministrationClient? AdminClient => _adminSession?.Client;
    private readonly AdministrationEditorHost _editors = new();
    private int _administrationOpenRevision;

    [ObservableProperty] public partial Administration.AdministrationViewModel? Administration { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatCovered), nameof(IsTopBarCovered))]
    public partial bool IsAdministrationOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContextAdminOpen), nameof(IsCompactAdminAction),
        nameof(IsAdminTechnicalInfoView),
        nameof(IsChatCovered), nameof(IsTopBarCovered))]
    public partial object? AdministrationTarget { get; private set; }

    public bool IsContextAdminOpen => AdministrationTarget is not null;

    public bool IsCompactAdminAction => AdministrationTarget is ViewModels.Administration.MemberModerationViewModel or ViewModels.Administration.AdminUserViewModel;
    public bool IsAdminTechnicalInfoView => AdministrationTarget is Administration.AdminUserViewModel { ShowDiagnostics: true };

    public bool CanOpenAdministration => ActiveContext?.IsConnected == true &&
                                         Chat?.CanOpenAdministration == true;

    public bool CanViewParticipantDiagnostics => AdminClient?.CanOpenSection("diagnostics") == true;

    internal ChannelPermission EveryoneServerPermissions => Chat?.EveryoneServerPermissions ?? ChannelPermission.None;

    internal ChannelPermission GetEveryoneServerPermissions(ServerContextEntry entry)
    {
        return _chats.GetValueOrDefault(new TextContextKey(entry.InstanceId, entry.UserId))?.EveryoneServerPermissions ??
               ChannelPermission.None;
    }

    public bool CanOpenServerAdministration(ServerContextEntry? entry)
    {
        if (entry?.IsConnected != true) return false;
        var key = new TextContextKey(entry.InstanceId, entry.UserId);
        return _chats.TryGetValue(key, out var chat) && chat.CanOpenAdministration;
    }

    [RelayCommand(CanExecute = nameof(CanOpenServerAdministration))]
    private async Task OpenServerAdministrationAsync(ServerContextEntry? entry)
    {
        if (!CanOpenServerAdministration(entry)) return;
        if (!ReferenceEquals(ActiveContext, entry) && !await TrySelectContextAsync(entry)) return;
        OpenAdministration();
    }

    public bool HasAdminAccess => AdminClient?.HasFullAccess == true;
    public bool HasAdministrationWorkspaceAccess => AdminClient?.CanOpenPanel == true;
    public bool CanManageServerRoles => AdminClient?.CanManageRoles == true;

    private void RefreshAdministrationContext()
    {
        OnPropertyChanged(nameof(CanOpenAdministration));
        var entry = ActiveContext;
        var reopen = false;
        if (_adminSession is { } current && ReferenceEquals(current.Owner, entry) && entry.IsConnected)
        {
            if (entry.UserId == Guid.Empty) return;
            if (entry.UserId == current.ProfileId)
            {
                current.RefreshCredentials();
                return;
            }

            reopen = IsAdministrationOpen;
        }
        DisposeAdministration();
        if (entry is not { IsConnected: true } || _contextManager is null) return;

        var client = new AdministrationClient(_apis.Administration, _contextManager, entry.Context);
        _adminSession = new AdministrationSession(entry, client, _logger, OnAdministrationAccessChanged,
            _lifetime.Token);
        if (reopen)
        {
            EnsureAdministrationWorkspace();
            IsAdministrationOpen = true;
        }
        _ = _adminSession.RefreshAccessAsync();
    }

    private Administration.AdministrationViewModel? EnsureAdministrationWorkspace()
    {
        if (Administration is { } existing) return existing;
        if (AdminClient is not { } client) return null;
        var owner = _adminSession?.Owner;
        var model = new Administration.AdministrationViewModel(client, _logger, _apis.Emojis, _apis.Bots, _apis.Text,
            _apis.Application, _apis.Profiles, () => owner is not null &&
                _profiles.TryGetValue(owner.Key, out var profile) && profile.Matches(owner.Context) ? profile : null)
        {
            UnsavedChanges = UnsavedChanges
        };
        model.AutoModSettingsConfirmed = settings =>
        {
            if (ReferenceEquals(Administration, model) && ReferenceEquals(ActiveContext, _adminSession?.Owner))
                Chat?.ApplyAutoModSettings(settings);
        };
        model.BotInstallationsChanged = () =>
        {
            if (ReferenceEquals(Administration, model) && ReferenceEquals(ActiveContext, _adminSession?.Owner))
                Chat?.RefreshBotProposals();
        };
        model.CloseRequested += OnAdministrationClose;
        model.PropertyChanged += OnAdministrationChanged;
        model.NetworkSettings.UsageRead += _quotaMonitor.Observe;
        Administration = model;
        model.SetBotProposalCount(Chat?.PendingBotProposalCount ?? 0);
        return model;
    }

    private void NotifyWorkspaceAccess()
    {
        OnPropertyChanged(nameof(HasAdministrationWorkspaceAccess));
        RefreshUpdateNotices();
    }

    private void OnAdministrationAccessChanged(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, AdminClient)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(sender, AdminClient)) return;
            _quotaMonitor.Refresh();
            Administration?.RefreshNavigationAccess();
            Administration?.SetBotProposalCount(Chat?.PendingBotProposalCount ?? 0);
            RefreshAdministrationPermissions();
        });
    }

    private void OnAdministrationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(ViewModels.Administration.AdministrationViewModel.HasAdministrationAccess) or
            nameof(ViewModels.Administration.AdministrationViewModel.HasFullAccess) or nameof(ViewModels.Administration.AdministrationViewModel.CanManageRoles) or
            nameof(ViewModels.Administration.AdministrationViewModel.CanOpenPanel))) return;

        RefreshAdministrationPermissions();
    }

    private void RefreshAdministrationPermissions()
    {
        OnPropertyChanged(nameof(HasAdminAccess));
        OnPropertyChanged(nameof(CanViewParticipantDiagnostics));
        OnPropertyChanged(nameof(CanOpenAdministration));
        NotifyWorkspaceAccess();
        OnPropertyChanged(nameof(CanManageServerRoles));
        if (!HasAdministrationWorkspaceAccess)
            IsAdministrationOpen = false;
        _editors.RefreshAccess(AdminClient);
    }

    private void OnAdministrationClose(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, Administration)) return;
        IsAdministrationOpen = false;
        DisposeAdministrationWorkspace();
    }

    partial void OnIsAdministrationOpenChanged(bool value)
    {
        _administrationOpenRevision++;
        if (value)
        {
            if (EnsureAdministrationWorkspace() is { } model) _ = model.InitializeAsync();
        }
        else
        {
            Administration?.Hide(preserveParticipantsPage: _editors.ReturnToAdministration);
        }
    }

    [RelayCommand]
    private void OpenAdministration()
    {
        if (DeferSettingsExit(OpenAdministration)) return;
        RefreshAdministrationContext();
        if (EnsureAdministrationWorkspace() is null) return;
        CloseContextAdministration();
        if (AdministrationTarget is not null) return;
        IsSettingsOpen = false;
        IsServerPanelOpen = false;
        CloseCatalog();
        CloseProfileCard();
        IsAdministrationOpen = true;
    }

    internal async Task<Administration.ConnectionLinksViewModel?> PrepareConnectionLinkCreationAsync(ServerContextEntry entry)
    {
        if (!ReferenceEquals(ActiveContext, entry) && !await TrySelectContextAsync(entry)) return null;
        if (AdminClient is not { } client || _adminSession is not { } lifetime) return null;
        await lifetime.RefreshAccessAsync();
        if (!ReferenceEquals(ActiveContext, entry) || !ReferenceEquals(_adminSession?.Owner, entry) ||
            !ReferenceEquals(AdminClient, client) || !client.CanOpenPanel ||
            !client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks)) return null;
        return new Administration.ConnectionLinksViewModel(client, _logger, () => client.CanOpenPanel,
            () => client.CanOpenPanel && client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks),
            (_, _) => { }, lifetime.Token, retainCreationResult: true, writeCreatedLink: _clipboardTextWriter);
    }

    public async Task OpenAdminUserAsync(Guid userId, string displayName, string section = "roles",
        bool returnToAdministration = false)
    {
        var canOpenSection = section switch
        {
            "roles" => CanManageServerRoles,
            "diagnostics" => CanViewParticipantDiagnostics,
            _ => HasAdminAccess
        };
        if (!canOpenSection ||
            AdminClient is not { } administrationClient)
        {
            if (section != "diagnostics") OpenAdministration();
            return;
        }

        if (!PrepareAdministrationEditor(returnToAdministration)) return;
        var model = new Administration.AdminUserViewModel(administrationClient, userId, displayName, _logger,
            ReadParticipantVoiceDiagnosticsAsync)
        { UnsavedChanges = UnsavedChanges };
        model.SetClipboardTextWriter(_clipboardTextWriter);
        model.SelectedSection = section;
        await _editors.ShowAsync(model);
    }

    private async Task<Media.MediaTransportDiagnostics?> ReadParticipantVoiceDiagnosticsAsync(
        ParticipantVoiceInfoDto participant, CancellationToken cancellationToken)
    {
        var voice = Voice;
        var context = ActiveContext;
        if (voice is null || context is not { IsConnected: true } ||
            voice.CurrentVoiceServer != context.Key || voice.CurrentVoiceChannelId != participant.ChannelId)
            return null;

        var sample = await voice.ReadNetworkDiagnosticsAsync(cancellationToken);
        if (!ReferenceEquals(Voice, voice) || ActiveContext?.Key != context.Key ||
            voice.CurrentVoiceServer != context.Key || voice.CurrentVoiceChannelId != participant.ChannelId ||
            sample is null || DateTimeOffset.UtcNow - sample.CapturedAt > TimeSpan.FromSeconds(10))
            return null;

        return sample;
    }

    public bool CanEditChannelSettings(ChannelSummary? channel)
    {
        return channel is { IsAfk: false } &&
               (channel.Permissions & (ChannelPermission.ManageChannels | ChannelPermission.ManageChannel)) != 0 ||
               channel is { IsTemporary: true } && channel.TemporaryOwnerId == Chat?.UserId ||
               channel is null && Chat?.CanManageChannels == true;
    }

    public bool CanCreateAnnouncementChannel => AdminClient is { CanManageAnnouncements: true } client &&
                                                client.CanOpenSection("channels");

    internal bool EveryoneCanEditChannelSettings(ChannelSummary? channel)
    {
        if (channel is null) return EveryoneServerPermissions.HasFlag(ChannelPermission.ManageChannels);
        if (channel.IsTemporary && channel.TemporaryOwnerId == Chat?.UserId) return true;
        if (channel.EveryonePermissions is not { } permissions || !permissions.HasFlag(ChannelPermission.ViewChannel))
            return false;
        return (permissions & (ChannelPermission.ManageChannels | ChannelPermission.ManageChannel)) != 0;
    }

    public async Task OpenProfileChannelAsync(ChannelSummary? channel, ChannelType type, Guid? initialParentId = null)
    {
        if (!CanEditChannelSettings(channel) || ActiveContext is not { } owner || Chat is not { } chat ||
            AdminClient is not { } administrationClient) return;
        var api = _apis.Management;
        if (!PrepareAdministrationEditor()) return;
        var context = owner.Context;
        var model = new Administration.AdminChannelViewModel(administrationClient, channel?.Id, type, _logger,
            initialParentId: initialParentId)
        {
            UnsavedChanges = UnsavedChanges,
            ProfileEditor = new ProfileChannelEditorContext(api, context.ServerAddress,
                () => context.SessionToken ?? throw new InvalidOperationException("The profile is disconnected."),
                channel?.Permissions ?? ChannelPermission.ManageChannels, channel, chat.ServerChannels, context.UserId)
        };
        await _editors.ShowAsync(model);
    }

    public async Task OpenAdminChannelAsync(Guid? channelId, ChannelType type, bool accessOnly = false,
        Guid? initialParentId = null)
    {
        if (Chat?.ServerChannels.FirstOrDefault(item => item.Id == channelId) is { IsTemporary: true } temporary)
        {
            await OpenProfileChannelAsync(temporary, type);
            return;
        }

        if (AdminClient is not { } administrationClient ||
            !administrationClient.CanOpenSection(accessOnly ? "channelAccess" : "channels"))
        {
            OpenAdministration();
            return;
        }

        if (!PrepareAdministrationEditor()) return;
        var model = new Administration.AdminChannelViewModel(administrationClient, channelId, type, _logger, accessOnly,
            initialParentId: initialParentId)
        { UnsavedChanges = UnsavedChanges };
        await _editors.ShowAsync(model);
    }

    public async Task OpenAdminAnnouncementChannelAsync()
    {
        if (!CanCreateAnnouncementChannel || AdminClient is not { } administrationClient) return;
        if (!PrepareAdministrationEditor()) return;
        var model = new Administration.AdminChannelViewModel(administrationClient, null, ChannelType.Text, _logger,
            announcementCreation: true)
        { UnsavedChanges = UnsavedChanges };
        await _editors.ShowAsync(model);
    }

    private void OnChatKickedFromServer(Chat.TextChatViewModel chat) =>
        UiEvent.Observe(HandleServerKickAsync(chat));

    private async Task HandleServerKickAsync(Chat.TextChatViewModel chat)
    {
        if (CurrentChatContext(chat) is not { } context) return;
        var entry = Contexts.FirstOrDefault(value => ReferenceEquals(value.Context, context));
        if (entry is null) return;
        await ChangeContextAsync(ServerLeaveAction.Disconnect, entry);
        if (ActiveContext is null) SetConnectionStatus("ConnectionError_Kicked");
    }

    private bool PrepareAdministrationEditor(bool returnToAdministration = false)
    {
        if (returnToAdministration && !IsAdministrationOpen) return false;
        _editors.RequestClose();
        if (AdministrationTarget is not null) return false;
        _editors.ReturnToAdministration = IsAdministrationOpen;
        IsAdministrationOpen = false;
        CloseProfileCard();
        return true;
    }

    private void CloseContextAdministration() => _editors.RequestClose();

    public async Task<AdministrationSnapshotDto?> GetAdminContextSnapshotAsync()
    {
        if (AdminClient is not { } client || _adminSession is not { } lifetime) return null;
        try
        {
            var snapshot = await client.ExecuteAsync((api, address, session, ct) =>
                api.GetAdministrationSnapshotAsync(address, session, ct), lifetime.Token);
            return !lifetime.IsCancellationRequested && ReferenceEquals(client, AdminClient)
                ? snapshot
                : null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "AdminContextMenu");
            if (ReferenceEquals(client, AdminClient)) OpenAdministration();
            return null;
        }
    }

    private void DisposeAdministration()
    {
        VoiceAdminStatus = string.Empty;
        _editors.Reset();
        IsAdministrationOpen = false;
        _quotaMonitor.Stop();
        _adminSession?.Dispose();
        _adminSession = null;
        DisposeAdministrationWorkspace();
        OnPropertyChanged(nameof(HasAdminAccess));
        NotifyWorkspaceAccess();
        OnPropertyChanged(nameof(CanManageServerRoles));
    }

    private void DisposeAdministrationWorkspace()
    {
        if (Administration is not { } model) return;
        model.CloseRequested -= OnAdministrationClose;
        model.PropertyChanged -= OnAdministrationChanged;
        model.NetworkSettings.UsageRead -= _quotaMonitor.Observe;
        model.Dispose();
        Administration = null;
    }
}
