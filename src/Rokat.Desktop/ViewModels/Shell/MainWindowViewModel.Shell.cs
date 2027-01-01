using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Coordinates the communication workspace, personal layout and readability preferences.</summary>
public sealed partial class MainWindowViewModel
{
    internal DesktopShellPreferences ShellPreferences { get; } = DesktopShellPreferences.Load();
    internal event Action<DesktopAppearanceChange>? AppearanceChanged;

    internal bool UseCpuScreenProcessing => ShellPreferences.UseCpuScreenProcessing;

    private readonly TextChannelNavigationPreferences _navigationPreferences =
        new(DesktopDataDirectory.File("text-navigation.json"), DesktopProfileFiles.Adapter);

    [ObservableProperty] public partial long NotificationUnreadCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatCovered))]
    public partial bool IsServerPanelOpen { get; set; }

    private enum WorkspacePage { Main, Discovery, Settings, Catalog }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullPageOpen), nameof(ShowDirectMessagesWorkspace), nameof(ShowChannelConversation), nameof(ShowVoiceRoomWorkspace),
        nameof(ShowNewsWorkspace), nameof(IsNewsSelected), nameof(NewsToggleText), nameof(ShowWelcomeWorkspace),
        nameof(ShowWorkspaceIllustration), nameof(ShowServerSetup))]
    private partial WorkspacePage CurrentPage { get; set; }

    public bool IsFullPageOpen => CurrentPage != WorkspacePage.Main;

    /// <summary>Includes the feed and conversations that can also open without a server page.</summary>
    public bool IsHeaderWorkspaceOpen => IsFullPageOpen || IsDirectMessagesOpen || ShowNewsWorkspace;

    /// <summary>Offers discovery outside the server workspace, except during initial server setup.</summary>
    public bool ShowServerDiscoveryEntry => !HasServerSetup && (!HasChat || IsHeaderWorkspaceOpen);

    [RelayCommand]
    private void ToggleSettings()
    {
        if (IsSettingsOpen) ReturnToServer();
        else IsSettingsOpen = true;
    }

    public bool IsSettingsOpen
    {
        get => CurrentPage == WorkspacePage.Settings;
        set
        {
            if (value == IsSettingsOpen || !value && DeferSettingsExit(() => IsSettingsOpen = false)) return;
            CurrentPage = value ? WorkspacePage.Settings : WorkspacePage.Main;
        }
    }

    public bool IsDiscoveryOpen
    {
        get => CurrentPage == WorkspacePage.Discovery;
        internal set
        {
            if (value == IsDiscoveryOpen || value && DeferSettingsExit(() => IsDiscoveryOpen = true)) return;
            CurrentPage = value ? WorkspacePage.Discovery : WorkspacePage.Main;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsTab), nameof(SelectedSettingsPage))]
    [NotifyPropertyChangedFor(nameof(IsGeneralSettingsTab), nameof(IsSoundSettingsTab),
        nameof(IsProfileSettingsTab), nameof(IsDesktopNotificationsSettingsTab))]
    [NotifyPropertyChangedFor(nameof(IsInterfaceSettingsTab), nameof(IsAudioSettingsOpen))]
    [NotifyPropertyChangedFor(nameof(IsGamesSettingsTab), nameof(IsShortcutSettingsTab))]
    [NotifyPropertyChangedFor(nameof(IsDevicesSettingsTab), nameof(IsAboutSettingsTab))]
    [NotifyPropertyChangedFor(nameof(SettingsTitle))]
    private partial ShellSettingsPage SettingsTabValue { get; set; } = ShellSettingsPage.FromTab("profile");

    private readonly ChannelNavigationList _channelNavigation = new();
    public IReadOnlyList<object> ChannelNavigationRows => _channelNavigation.Rows;
    public bool HasChannelNavigationEntries => _channelNavigation.HasEntries;

    private void RefreshChannelNavigation()
    {
        var rooms = VoiceNavigationChannels.ToArray();
        if (SelectedVoiceRoom is { } selected && (!rooms.Contains(selected) || selected.Summary.IsArchived))
            SelectedVoiceRoom = rooms.FirstOrDefault(room => room.Summary.Id == selected.Summary.Id && !room.Summary.IsArchived);
        var hadEntries = HasChannelNavigationEntries;
        _channelNavigation.Update(Chat?.TextNavigationChannels ?? [], rooms, HasVoiceControls);
        if (HasChannelNavigationEntries != hadEntries) OnPropertyChanged(nameof(HasChannelNavigationEntries));
    }

    private readonly ServerNavigationList _serverNavigation;
    public ObservableCollection<Models.Video.ServerNavigationItem> ServerItems => _serverNavigation.Items;

    public bool IsNewsFeedEnabled(ServerContextEntry entry)
    {
        return ShellPreferences.IsNewsFeedEnabled(entry.Context);
    }

    private void SetNewsFeedEnabled(ServerContextEntry entry, bool enabled)
    {
        ShellPreferences.SetNewsFeedEnabled(entry.Context, enabled);
        QueueNetworkChange();
        RefreshNewsSubscriptions();
    }

    private void RefreshNewsSubscriptions()
    {
        _newsController.Prune();
        _ = RefreshNewsFeedAsync();
    }

    [RelayCommand]
    private void ToggleNewsFeed(ServerContextEntry? entry)
    {
        if (entry is null) return;
        SetNewsFeedEnabled(entry, !IsNewsFeedEnabled(entry));
    }

    public IEnumerable<Models.Voice.VoiceChannelItem> VoiceNavigationChannels =>
        Chat?.VisibleVoiceChannels ?? _channelNavigation.FallbackRooms;

    private readonly VoiceRoomNavigation _voiceNavigation;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task JoinVoiceChannelAsync(ChannelSummary? channel)
    {
        if (channel is not null)
        {
            InvalidateContentLinkNavigation();
            OpenVoiceRoomWorkspace(channel.Id);
        }
        await JoinVoiceChannelCoreAsync(channel, _lifetime.Token);
    }

    private Task<bool> JoinVoiceChannelCoreAsync(ChannelSummary? channel, CancellationToken cancellationToken) =>
        _voiceNavigation.JoinAsync(channel, CurrentProfile, SelfDisplayName, cancellationToken);

    partial void OnCurrentPageChanged(WorkspacePage oldValue, WorkspacePage newValue)
    {
        if (IsFullPageOpen)
        {
            IsServerPanelOpen = false;
            InvalidateContentLinkNavigation();
            CloseProfileCard();
        }
        if (IsDirectMessagesOpen && (oldValue == WorkspacePage.Main || newValue == WorkspacePage.Main))
            DirectMessages?.SetVisible(!IsFullPageOpen);
        else if (IsFullPageOpen)
            DirectMessages?.CancelNavigation();

        if (oldValue == WorkspacePage.Discovery || IsDiscoveryOpen)
            OnPropertyChanged(nameof(IsDiscoveryOpen));

        if (oldValue == WorkspacePage.Catalog || IsCatalogOpen)
        {
            // Retire the folder read on navigation. Transfers belong to the server session.
            if (oldValue == WorkspacePage.Catalog && Chat?.Catalog is { IsOpen: true } catalog)
                catalog.CloseCommand.Execute(null);
            OnPropertyChanged(nameof(IsCatalogOpen));
        }

        if (oldValue != WorkspacePage.Settings && !IsSettingsOpen) return;
        if (IsSettingsOpen) PrepareSettingsPage();
        else
        {
            RefreshNotificationRouting();
            EndSettingsSession();
        }
        StopInactiveAudioPreview();
        OnPropertyChanged(nameof(IsSettingsOpen));
        OnPropertyChanged(nameof(IsAudioSettingsOpen));
    }

    /// <summary>Identifies the visible page in the application settings view.</summary>
    public string SettingsTab
    {
        get => SettingsTabValue.Tab;
        set => SettingsTabValue = ShellSettingsPage.FromTab(value);
    }

    partial void OnSettingsTabValueChanged(ShellSettingsPage oldValue, ShellSettingsPage newValue)
    {
        if (oldValue.Tab == "devices") NetworkSettings?.ClearSensitiveInput();
        FocusNetworkSection = false;
        if (newValue.Tab != "general") GeneralSettings?.CancelDeleteChats();
        if (IsSettingsOpen) PrepareSettingsPage();
        StopInactiveAudioPreview();
    }

    private void StopInactiveAudioPreview()
    {
        if (IsAudioSettingsOpen || Voice is null) return;
        Voice.CancelPushToTalkKeyAssignment();
        _ = Voice.StopMicrophoneTestAsync();
    }

    private void PrepareSettingsPage()
    {
        if (SettingsTab == "general")
        {
            GeneralSettings ??= new GeneralSettingsViewModel(ShellPreferences, _logger, _directMessageService,
                _lifetime.Token);
            GeneralSettings.RefreshWindowsStartupRegistration();
        }

        if (SettingsTab == "interface")
            InterfaceSettings ??= new InterfaceSettingsViewModel(ShellPreferences, NotifyAppearanceChanged);
        if (IsDevicesSettingsTab || IsGeneralSettingsTab) NetworkSettings ??= new Profile.NetworkSettingsViewModel();
        if (SettingsTab == "notifications" && DesktopNotificationsSettings is null)
            ConfigureDesktopNotificationSettings(new Notifications.DesktopNotificationSettingsViewModel());
        RefreshNotificationRouting();
        if (SettingsTab == "binds") ShortcutSettings ??= new ShortcutSettingsViewModel();
        if (SettingsTab == "games")
        {
            EnsureGameActivitySettings();
            EnsureGameOverlaySettings();
        }

        if (IsDevicesSettingsTab)
        {
            EnsureProfileExport();
            EnsureDeviceSettings();
            if (DeviceSettings is not null) _ = DeviceSettings.RefreshCommand.ExecuteAsync(null);
        }

        if (IsProfileSettingsTab) EnsureProfileEditor();
    }

    internal object? SelectedSettingsPage => SettingsTab switch
    {
        "profile" => ProfileEditor,
        "interface" => InterfaceSettings,
        "notifications" => DesktopNotificationsSettings,
        "devices" => DeviceSettings,
        "binds" => ShortcutSettings,
        "sound" or "games" or "about" => this,
        _ => GeneralSettings
    };

    internal GeneralSettingsViewModel? GeneralSettings { get; private set; }
    private ShortcutSettingsViewModel? ShortcutSettings { get; set; }

    [ObservableProperty] public partial InterfaceSettingsViewModel? InterfaceSettings { get; private set; }

    [ObservableProperty]
    public partial Notifications.DesktopNotificationSettingsViewModel?
        DesktopNotificationsSettings
    { get; private set; }

    private Notifications.NotificationRoutingEditor? _notificationRouting;

    internal void ConfigureDesktopNotificationSettings(Notifications.DesktopNotificationSettingsViewModel settings)
    {
        DesktopNotificationsSettings = settings;
        _notificationRouting = new Notifications.NotificationRoutingEditor(settings, _logger);
        RefreshNotificationRouting();
    }

    private void RefreshNotificationRouting()
    {
        var current = IsSettingsOpen && IsDesktopNotificationsSettingsTab &&
            ActiveContext is { IsConnected: true } entry && Chat is { } chat &&
            entry.InstanceId == chat.ContextKey.InstanceId && entry.UserId == chat.ContextKey.ProfileId ? chat : null;
        _notificationRouting?.Bind(current);
    }

    public DesktopThemeOption SelectedTheme => DesktopThemeOption.FromId(ShellPreferences.ThemeId);

    private void NotifyAppearanceChanged(DesktopAppearanceChange change)
    {
        AppearanceChanged?.Invoke(change);
        QueueNetworkChange();
        if (change == DesktopAppearanceChange.Theme) OnPropertyChanged(nameof(SelectedTheme));
    }

    public bool IsAboutSettingsTab => SettingsTab == "about";

    public bool IsGeneralSettingsTab => SettingsTab == "general";

    public TextValue SettingsTitle => SettingsTabValue.Title;

    public bool IsSoundSettingsTab => SettingsTab == "sound";
    public bool IsProfileSettingsTab => SettingsTab == "profile";
    public bool IsInterfaceSettingsTab => SettingsTab == "interface";
    public bool IsDesktopNotificationsSettingsTab => SettingsTab == "notifications";
    public bool IsGamesSettingsTab => SettingsTab == "games";
    public bool IsShortcutSettingsTab => SettingsTab == "binds";

    public bool HasGameDraft => GameActivitySettings?.HasChanges == true || GameOverlaySettings?.HasChanges == true;

    private void OnGameSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Profile.GameActivitySettingsViewModel.HasChanges))
            OnPropertyChanged(nameof(HasGameDraft));
    }

    [RelayCommand]
    private async Task SaveGameSettingsAsync()
    {
        if (GameActivitySettings is not { } games) return;
        var savedActivity = games.HasChanges;
        var overlay = GameOverlaySettings is { HasChanges: true } changedOverlay ? changedOverlay : null;
        var overlayDraft = overlay?.CaptureDraft();
        if (!await games.SaveAsync()) return;
        if (overlay is not null && overlayDraft is not null)
        {
            overlay.Save(overlayDraft);
            if (savedActivity && overlay.SaveFailed) overlay.ReportPartialSave();
        }
    }

    [RelayCommand]
    private void CancelGameSettings()
    {
        if (GameActivitySettings?.IsBusy == true) return;
        GameActivitySettings?.Restore();
        GameOverlaySettings?.Cancel();
    }

    public bool IsAudioSettingsOpen
    {
        get => IsSettingsOpen && SettingsTab == "sound" && HasVoiceControls;
        set
        {
            if (value)
            {
                if (HasVoiceControls) OpenAudioSettings();
            }
            else if (IsAudioSettingsOpen)
            {
                SettingsTab = "general";
            }
        }
    }

    public bool IsChatCovered => IsServerPanelOpen || IsTopBarCovered;

    public bool IsTopBarCovered => IsAdministrationOpen || IsContextAdminOpen;

    [ObservableProperty]
    private partial int CatalogViewModeValue { get; set; }

    partial void OnCatalogViewModeValueChanged(int value)
    {
        if (ShellPreferences.CatalogCardsView == (value == 1)) return;
        ShellPreferences.CatalogCardsView = value == 1;
        QueueNetworkChange();
        ShellPreferences.Save();
        foreach (var catalog in _chats.Values.Select(chat => chat.Catalog).Append(Chat?.Catalog)
                     .OfType<Files.FileCatalogViewModel>().Distinct())
            catalog.IsCardsView = ShellPreferences.CatalogCardsView;
    }

    public ServerAppearanceDto? ServerAppearance => Chat?.ServerAppearance;
    public bool CanConfigureServerDecoration => ActiveContext is not null;

    public bool EnableServerDecoration
    {
        get => ActiveContext is not { } entry || ShellPreferences.IsServerDecorationEnabled(entry.Context);
        set
        {
            if (ActiveContext is not { } entry || EnableServerDecoration == value) return;
            ShellPreferences.SetServerDecorationEnabled(entry.Context, value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChannelPanelWidth), nameof(IsChannelPanelVisible))]
    public partial bool ShowChannels { get; set; }

    partial void OnShowChannelsChanged(bool value)
    {
        if (ShellPreferences.ShowChannels == value) return;
        ShellPreferences.ShowChannels = value;
        ShellPreferences.Save();
    }

    public bool ShowParticipants
    {
        get => ActiveContext is { } entry
            ? ShellPreferences.IsParticipantsVisible(entry.Context)
            : ShellPreferences.ShowParticipants;
        set
        {
            if (ShowParticipants == value) return;
            if (ActiveContext is { } entry)
            {
                ShellPreferences.SetParticipantsVisible(entry.Context, value);
            }
            else
            {
                ShellPreferences.ShowParticipants = value;
                ShellPreferences.Save();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(ParticipantPanelWidth));
            OnPropertyChanged(nameof(IsParticipantPanelVisible));
        }
    }

    public bool PreferParticipantsWhenNarrow
    {
        get => ShellPreferences.PreferParticipantsWhenNarrow;
        private set
        {
            if (ShellPreferences.PreferParticipantsWhenNarrow == value) return;
            ShellPreferences.PreferParticipantsWhenNarrow = value;
            ShellPreferences.Save();
        }
    }

    internal void OpenChannelsPanel()
    {
        PreferParticipantsWhenNarrow = false;
        ShowChannels = true;
    }

    internal void OpenParticipantsPanel()
    {
        PreferParticipantsWhenNarrow = true;
        ShowParticipants = true;
    }

    [RelayCommand]
    private void HideChannelsPanel() => ShowChannels = false;

    [RelayCommand]
    private void HideParticipantsPanel() => ShowParticipants = false;

    public double ChannelPanelWidth
    {
        get => ShellPreferences.ChannelPanelWidth;
        set
        {
            if (value is not (>= 180 and <= 360) ||
                value.Equals(ShellPreferences.ChannelPanelWidth)) return;
            ShellPreferences.ChannelPanelWidth = value;
            ShellPreferences.Save();
            OnPropertyChanged();
        }
    }

    public bool IsChannelPanelVisible => ShowChannels && HasChat;

    public double ParticipantPanelWidth
    {
        get => ShellPreferences.ParticipantPanelWidth;
        set
        {
            if (value is not (>= 180 and <= 360)) return;
            if (value.Equals(ShellPreferences.ParticipantPanelWidth)) return;
            ShellPreferences.ParticipantPanelWidth = value;
            ShellPreferences.Save();
            OnPropertyChanged();
        }
    }

    public Models.Video.ServerNavigationItem? ActiveServerItem
    {
        get => ServerItems.FirstOrDefault(item => ReferenceEquals(item.Entry, ActiveContext));
        set
        {
            if (value is null || ReferenceEquals(value, ActiveServerItem)) return;
            if (SelectServerItemCommand.CanExecute(value)) SelectServerItemCommand.Execute(value);
            else OnPropertyChanged();
        }
    }

    public TextValue ServerTitle => ActiveContext?.ServerName ?? TextValue.Resource("AppTitle");

    public TextValue TopBarContextText => ActiveContext is { IsConnected: true } active
        ? active.ServerName
        : TextValue.Resource("AppTitle");

    public TextValue ChatContextText => ActiveContext is { } entry && Chat is { } chat
        ? TextValue.Raw("{0} / {1}", entry.ServerName, chat.ChannelTitle)
        : TextValue.Resource("ShellNoChat");

    public bool IsParticipantPanelVisible => ShowParticipants && Chat is not null;
    public bool CanManageChannels => Chat?.CanManageChannels == true;

    public bool CanOpenCatalog => Chat?.CanOpenCatalog == true;
    internal bool TryDismissWorkspaceOverlay()
    {
        if (UnsavedChanges.IsOpen)
        {
            UnsavedChanges.Cancel();
            return true;
        }

        if (IsContextAdminOpen)
        {
            _editors.Dismiss();
            return true;
        }

        if (IsAdministrationOpen)
        {
            if (Administration is { IsNetworkConfirmationOpen: true } network)
                network.NetworkSettings.CancelConfirmationCommand.Execute(null);
            else if (Administration is { IsWorkspaceConfirmationVisible: true } refreshing)
                refreshing.CancelWorkspaceActionCommand.Execute(null);
            else Administration?.CloseCommand.Execute(null);
            return true;
        }

        return false;
    }

    public bool IsCatalogOpen => CurrentPage == WorkspacePage.Catalog;

    internal void CloseCatalog()
    {
        if (IsCatalogOpen) CurrentPage = WorkspacePage.Main;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenCatalogAsync()
    {
        if (!CanOpenCatalog) return Task.CompletedTask;
        if (DeferSettingsExit(() => OpenCatalogCommand.Execute(null))) return Task.CompletedTask;
        if (IsSettingsOpen) CurrentPage = WorkspacePage.Main;
        if (IsCatalogOpen)
        {
            ReturnToServer();
            return Task.CompletedTask;
        }

        return Chat is { } chat
            ? chat.OpenCatalogAsync(ShellPreferences.CatalogCardsView)
            : Task.CompletedTask;
    }

    partial void OnChatChanging(Chat.TextChatViewModel? value) => CloseCatalog();

    partial void OnChatChanged(Chat.TextChatViewModel? oldValue, Chat.TextChatViewModel? newValue)
    {
        SelectedVoiceRoom = null;
        oldValue?.DeactivatePanels();
    }

    [RelayCommand]
    private void OpenAudioSettings()
    {
        SettingsTab = "sound";
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void SelectSettingsTab(string? tab)
    {
        SettingsTab = tab ?? "general";
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    private void InitializeShell()
    {
        ShowChannels = ShellPreferences.ShowChannels;
        CatalogViewModeValue = ShellPreferences.CatalogCardsView ? 1 : 0;
        _channelNavigation.RefreshRequested += RefreshChannelNavigation;
        Contexts.CollectionChanged += OnContextsChanged;
        Contexts.CollectionChanged += OnNewsContextsChanged;
        _newsController.Items.CollectionChanged += OnNewsItemsChanged;
        PropertyChanged += OnShellPropertyChanged;
        SyncServerItems();
    }

    public bool ShowWelcomeDetails => !IsAddingServer && Contexts.Count == 0;

    private void OnContextsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        SyncServerItems();
        OnPropertyChanged(nameof(ShowWelcomeDetails));
    }

    private void OnVoiceNavigationChannelsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        RefreshVoiceNavigationFallback();
        RefreshChannelNavigation();
        RefreshShellState();
    }

    private void RefreshVoiceNavigationFallback() =>
        _channelNavigation.SetFallback(Voice?.Channels ?? [], CurrentProfile);

    private void RefreshVoiceNavigationSelection()
    {
        OnPropertyChanged(nameof(IsSelfVoiceConnecting));
        OnPropertyChanged(nameof(IsSelfVoiceSpeaking));
        _voiceNavigation.RefreshSelection();
        OnPropertyChanged(nameof(ShowVoiceErrorBanner));
    }

    private void SyncServerItems()
    {
        _serverNavigation.Sync(Contexts);
        RefreshShellState();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ServerPanelFeedback) or nameof(ShowPasswordPrompt):
                OnPropertyChanged(nameof(IsServerPanelWaiting));
                OnPropertyChanged(nameof(ServerPanelHint));
                if (args.PropertyName == nameof(ShowPasswordPrompt) && ShowPasswordPrompt) IsServerPanelOpen = true;
                break;
            case nameof(ShowNewsWorkspace):
                OnPropertyChanged(nameof(IsHeaderWorkspaceOpen));
                OnPropertyChanged(nameof(ShowServerDiscoveryEntry));
                _newsController.UpdateVisibility(ShowNewsWorkspace);
                break;
            case nameof(Chat) or nameof(ActiveContext) or nameof(ActiveContextStatusText):
                RefreshChatStartStatus();
                if (args.PropertyName is nameof(Chat) or nameof(ActiveContext))
                    DesktopNotificationsSettings?.RoutingSaveFailed = false;
                RefreshNotificationRouting();
                if (args.PropertyName == nameof(ActiveContext))
                {
                    RefreshSelectedPresence();
                    IsTemporaryRoomFormOpen = false;
                    TemporaryRoomCreateForm?.Dispose();
                    TemporaryRoomCreateForm = null;
                }
                RefreshShellState();
                if (args.PropertyName == nameof(Chat)) RefreshChannelNavigation();
                break;
            case nameof(ConnectionStatusText):
                RefreshShellState();
                break;
            case nameof(ShowVoiceRoomWorkspace) or nameof(IsChatCovered):
                OnPropertyChanged(nameof(ShowVoiceErrorBanner));
                RefreshRoomMediaState();
                break;
            case nameof(IsServerPanelOpen) or nameof(IsAddingServer) or nameof(IsViewingServerInformation):
                ServerDetails.SetMonitoring(IsServerPanelOpen && IsServerConnectionPanelVisible);
                AddServerForm?.Preview?.SetMonitoring(IsServerPanelOpen && IsAddingServer);
                _serverInformationDetails?.SetMonitoring(IsServerPanelOpen && !IsAddingServer &&
                                                         IsViewingServerInformation);
                break;
        }
    }

    private void OnShellChatChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is Chat.TextChatViewModel changed && args.PropertyName is
            nameof(ViewModels.Chat.TextChatViewModel.DeviceNotificationMode) or
            nameof(ViewModels.Chat.TextChatViewModel.IsNotificationDevice))
        {
            if (ReferenceEquals(changed, Chat)) RefreshNotificationRouting();
            if (_chats.TryGetValue(changed.ContextKey, out var current) && ReferenceEquals(current, changed))
                ApplyDirectAlertPolicy(changed);
        }

        if (args.PropertyName == nameof(ViewModels.Chat.TextChatViewModel.NotificationUnreadCount))
            RefreshNotificationUnreadCount();

        if (ReferenceEquals(sender, Chat) && Chat is { } activeChat)
            switch (args.PropertyName)
            {
                case nameof(ViewModels.Chat.TextChatViewModel.CanOpenCatalog):
                    OnPropertyChanged(nameof(CanOpenCatalog));
                    break;
                case nameof(ViewModels.Chat.TextChatViewModel.AutoModSettings)
                    when ReferenceEquals(ActiveContext, _adminSession?.Owner):
                    Administration?.AutoModeration?.ApplySettings(activeChat.AutoModSettings);
                    break;
                case nameof(ViewModels.Chat.TextChatViewModel.TextNavigationChannels):
                    RefreshChannelNavigation();
                    break;
                case nameof(ViewModels.Chat.TextChatViewModel.IsCatalogOpen):
                    // The catalog validates permissions before opening and can independently lose access.
                    if (activeChat.IsCatalogOpen && IsSettingsOpen) activeChat.Catalog?.CloseCommand.Execute(null);
                    else if (activeChat.IsCatalogOpen) CurrentPage = WorkspacePage.Catalog;
                    else CloseCatalog();
                    break;
                case nameof(ViewModels.Chat.TextChatViewModel.Catalog) when activeChat.Catalog is { } catalog:
                    CatalogViewModeValue = catalog.IsCardsView ? 1 : 0;
                    break;
            }

        switch (args.PropertyName)
        {
            case nameof(ViewModels.Chat.TextChatViewModel.AdministrationPermissions) when ReferenceEquals(sender, Chat):
                OnPropertyChanged(nameof(CanOpenAdministration));
                if (_adminSession is { } session) _ = session.RefreshAccessAsync();
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.MemberDirectory)
                when sender is Chat.TextChatViewModel source && CardSession.MatchesChat(source) &&
                     CardSession.UserId is { } cardUserId:
                CardSession.Refresh(cardUserId);
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.ServerChannels) when sender is Chat.TextChatViewModel chat:
                Voice?.UpdateServerChannels(chat.ContextKey.InstanceId, chat.UserId, chat.ServerChannels);
                if (ReferenceEquals(chat, Chat) &&
                    AdministrationTarget is Administration.AdminChannelViewModel { IsTemporary: true } editor &&
                    chat.ServerChannels.All(channel => channel.Id != editor.ChannelId)) _editors.Reset();
                break;
            case nameof(ViewModels.Chat.TextChatViewModel.ChannelTitle):
            case nameof(ViewModels.Chat.TextChatViewModel.TotalUnreadCount):
            case nameof(ViewModels.Chat.TextChatViewModel.ConnectionStateText):
            case nameof(ViewModels.Chat.TextChatViewModel.ErrorText):
            case nameof(ViewModels.Chat.TextChatViewModel.ServerAppearance):
            case nameof(ViewModels.Chat.TextChatViewModel.CanManageChannels):
            case nameof(ViewModels.Chat.TextChatViewModel.VisibleVoiceChannels):
            case nameof(ViewModels.Chat.TextChatViewModel.CanCreateTemporaryRooms):
                RefreshShellState();
                break;
        }
    }

    private void OnShellVoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ViewModels.Voice.VoiceViewModel.LeaveRequestVersion):
                RefreshVoiceNavigationSelection();
                break;
            case nameof(ViewModels.Voice.VoiceViewModel.Busy):
                TemporaryRoomCreateForm?.RefreshAvailability();
                RefreshVoiceNavigationSelection();
                break;
            case nameof(ViewModels.Voice.VoiceViewModel.Muted) or nameof(ViewModels.Voice.VoiceViewModel.Deafened):
                OnPropertyChanged(nameof(IsSelfVoiceSpeaking));
                break;
        }
        if (args.PropertyName is nameof(ViewModels.Voice.VoiceViewModel.CurrentVoiceText) or nameof(ViewModels.Voice.VoiceViewModel.MediaState)
            or nameof(ViewModels.Voice.VoiceViewModel.ErrorText) or nameof(ViewModels.Voice.VoiceViewModel.HasVoice)
            or nameof(ViewModels.Voice.VoiceViewModel.CurrentVoiceChannelId)
            or nameof(ViewModels.Voice.VoiceViewModel.SelectedMicrophone) or nameof(ViewModels.Voice.VoiceViewModel.SelectedOutput)) RefreshShellState();
    }

    private void RefreshShellState()
    {
        if (!CanCreateTemporaryRooms) IsTemporaryRoomFormOpen = false;
        RefreshAdministrationContext();
        AttachVoiceWorkspace();
        if (!HasVoiceControls && SettingsTab == "sound") SettingsTab = "general";
        RefreshVoiceNavigationSelection();
        RefreshNotificationUnreadCount();
        _serverNavigation.RefreshBadges(_chats);
        foreach (var property in new[]
                 {
                     nameof(CanOpenCatalog), nameof(IsTopBarCovered), nameof(CanManageChannels),
                     nameof(ServerTitle), nameof(TopBarContextText), nameof(ActiveServerItem),
                     nameof(ChatContextText), nameof(HasVoiceControls),
                     nameof(IsParticipantPanelVisible), nameof(ParticipantPanelWidth),
                     nameof(ServerAppearance), nameof(EnableServerDecoration), nameof(CanConfigureServerDecoration),
                     nameof(ShowParticipants),
                     nameof(CanCreateTemporaryRooms),
                     nameof(IsChannelPanelVisible), nameof(ChannelPanelWidth)
                 }) OnPropertyChanged(property);
        TemporaryRoomCreateForm?.RefreshAvailability();
    }

    private void RefreshNotificationUnreadCount() =>
        NotificationUnreadCount = _chats.Values.Sum(chat => chat.NotificationUnreadCount);

    private void DisposeShell()
    {
        TemporaryRoomCreateForm?.Dispose();
        TemporaryRoomCreateForm = null;
        PropertyChanged -= OnShellPropertyChanged;
        DisposeAdministration();
        _voiceWorkspace.Dispose();
        _channelNavigation.RefreshRequested -= RefreshChannelNavigation;
        _channelNavigation.Dispose();
        Contexts.CollectionChanged -= OnContextsChanged;
        Contexts.CollectionChanged -= OnNewsContextsChanged;
        _newsController.Items.CollectionChanged -= OnNewsItemsChanged;
        _newsController.Dispose();
        if (Voice is not null)
        {
            Voice.PropertyChanged -= OnShellVoiceChanged;
            Voice.Channels.CollectionChanged -= OnVoiceNavigationChannelsChanged;
        }

        _serverNavigation.Dispose();
    }
}
