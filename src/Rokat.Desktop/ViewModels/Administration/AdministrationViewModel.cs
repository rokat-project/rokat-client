using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Services.Profiles;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns the server administration workspace for the current editing session.</summary>
public sealed partial class AdministrationViewModel : ObservableObject, IDisposable
{
    private const string AppearanceSection = "appearance";
    private const string AppearanceAccentsSection = "appearanceAccents";
    private const string AppearanceEmojisSection = "appearanceEmojis";
    private const string ServerLogsSection = "serverLogs";

    private readonly ILogger _logger;
    private readonly IServerEmojiApi _emojiApi;
    private readonly IBotApi? _botApi;
    private readonly ITextChannelApi? _textApi;
    private readonly IAppApi? _directoryApi;
    private readonly IProfileApi? _profileApi;
    private readonly Func<ProfileSession?>? _profileSessionProvider;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _loadedSections = [];
    private readonly DispatcherTimer _monitorTimer;
    private bool _disposed;
    private bool _visible;
    private bool _monitorRefreshing;
    private bool _sectionLoadPending;
    private long _sectionVisit;
    private bool _supportsBots;
    private AdministrationSnapshotDto? _snapshot;

    public AdministrationViewModel(AdministrationClient client, ILogger logger, IServerEmojiApi emojiApi,
        IBotApi? botApi = null, ITextChannelApi? textApi = null, IAppApi? directoryApi = null,
        IProfileApi? profileApi = null, Func<ProfileSession?>? profileSessionProvider = null)
    {
        Client = client;
        NetworkSettings = new NetworkSettingsViewModel(client);
        NetworkSettings.PropertyChanged += OnNetworkSettingsPropertyChanged;
        _emojiApi = emojiApi;
        _botApi = botApi;
        _textApi = textApi;
        _directoryApi = directoryApi;
        _profileApi = profileApi;
        _profileSessionProvider = profileSessionProvider;
        _logger = logger;
        Sections =
        [
            new AdministrationSection("overview", "UiOverview"),
            new AdministrationSection("general", "UiGeneral"),
            new AdministrationSection("forumLimits", "AdminForumLimitsTitle"),
            new AdministrationSection("connection", "UiConnection"),
            new AdministrationSection("media", "AdminUxMedia"),
            new AdministrationSection("runtimeSettings", "AdminRuntimeLimitsTab"),
            new AdministrationSection("integrations", "AdminIntegrations"),
            new AdministrationSection(AppearanceSection, "AdminAppearanceProfile"),
            new AdministrationSection(AppearanceAccentsSection, "AdminAppearanceAccentsGroup"),
            new AdministrationSection(AppearanceEmojisSection, "UiEmoji"),
            new AdministrationSection("roles", "AdminRoles"),
            new AdministrationSection("bans", "AdminBans"),
            new AdministrationSection("adminParticipants", "UiParticipants"),
            new AdministrationSection("automod", "AdminAutoMod"),
            new AdministrationSection("fileLimits", "AdminFileWorkspace"),
            new AdministrationSection("dataRetention", "AdminDataRetention"),
            new AdministrationSection("network", "UiRokatNetwork"),
            new AdministrationSection("performance", "AdminPerformance"),
            new AdministrationSection("diagnostics", "AdminDiagnosticsServices"),
            new AdministrationSection(ServerLogsSection, "UiServerLogs"),
            new AdministrationSection("audit", "AdminPageAudit")
        ];
        NavigationGroups = CreateNavigationGroups();
        MetricPager.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MetricPager.Page) or nameof(MetricPager.PageSize))
                OnPropertyChanged(nameof(PagedMetrics));
        };
        UploadPager.PropertyChanged += (_, _) => OnPropertyChanged(nameof(PagedUploads));
        ChartPeriod = ChartPeriods[0];
        SelectedSection = Sections[0];
        foreach (var permission in Enum.GetValues<ChannelPermission>().Where(value =>
                     value != ChannelPermission.None && (value & ChannelPermissionCatalog.ChannelOnlyPermissions) == 0))
        {
            var item = new AdministrationPermissionItem(permission);
            item.PropertyChanged += OnRolePermissionChanged;
            RolePermissions.Add(item);
        }

        string[] permissionGroupNames =
        [
            "UiChannels", "UiMessages", "UiVoiceAndVideo",
            "UiFiles", "AdminPermissionGroupMembers", "AdminPermissionGroupServer"
        ];
        RolePermissionGroups = (AdministrationPermissionGroup[])[.. permissionGroupNames.Select(name =>
            new AdministrationPermissionGroup(name,
                (AdministrationPermissionItem[])[.. RolePermissions.Where(permission => permission.GroupNameKey == name)
                    .OrderBy(permission => permission.Permission switch
                    {
                        ChannelPermission.OpenAdminPanel => -1,
                        ChannelPermission.ActOnAdministration => 1,
                        _ => 0
                    })]))];
        _monitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _monitorTimer.Tick += OnMonitorTick;
        Client.StateChanged += OnClientStateChanged;
        RefreshRolePresentation();
    }

    public AdministrationClient Client { get; }
    public NetworkSettingsViewModel NetworkSettings { get; }
    internal Action<AutoModSettingsDto>? AutoModSettingsConfirmed { get; set; }
    internal Action? BotInstallationsChanged { get; set; }
    public ConnectionLinksViewModel? ConnectionLinksPanel { get; private set; }
    public AdministrationLogsViewModel? LogsPanel { get; private set; }
    public AdministrationAuditViewModel? AuditPanel { get; private set; }
    public AdministrationBansViewModel? BansPanel { get; private set; }
    public AdministrationParticipantsViewModel? ParticipantsPanel { get; private set; }
    [ObservableProperty] public partial AutoModerationViewModel? AutoModeration { get; private set; }
    [ObservableProperty] public partial Chat.ServerEmojiCatalogViewModel? EmojiCatalog { get; private set; }
    [ObservableProperty] public partial BotIntegrationsViewModel? BotIntegrations { get; private set; }
    private bool CanManageIntegrations => _supportsBots && _botApi is not null && _textApi is not null &&
                                          _directoryApi is not null && Client.CanOpenSection("integrations");

    // The runtime-only template must not create the installation editor or request its data.
    public object? IntegrationWorkspace => CanManageIntegrations ? BotIntegrations : CanManageServerSettings ? this : null;

    private ConnectionLinksViewModel GetConnectionLinksPanel()
    {
        if (ConnectionLinksPanel is { } existing) return existing;
        ConnectionLinksPanel = new ConnectionLinksViewModel(Client, _logger, () => CanEdit,
            () => CanManageConnectionLinks,
            (status, error) =>
            {
                Status = status;
                StatusIsError = error;
            }, _lifetime.Token);
        OnPropertyChanged(nameof(ConnectionLinksPanel));
        return ConnectionLinksPanel;
    }

    private AdministrationLogsViewModel? GetLogsPanel()
    {
        if (LogsPanel is { } existing) return existing;
        if (!Client.CanOpenSection("diagnostics")) return null;
        LogsPanel = new AdministrationLogsViewModel(Client, _logger, _lifetime.Token);
        OnPropertyChanged(nameof(LogsPanel));
        return LogsPanel;
    }

    private void EnsureAuditPanel()
    {
        if (AuditPanel is not null || !Client.CanOpenSection("audit")) return;
        AuditPanel = new AdministrationAuditViewModel();
        AuditPanel.SetBusy(IsBusy);
        AuditPanel.SetCanEdit(CanEdit && Client.CanOpenSection("audit"));
        OnPropertyChanged(nameof(AuditPanel));
        UpdateAuditPanelItems();
    }

    private AdministrationBansViewModel? GetBansPanel()
    {
        if (BansPanel is { } existing) return existing;
        if (!Client.CanOpenSection("bans")) return null;
        BansPanel = new AdministrationBansViewModel();
        BansPanel.SetBusy(IsBusy);
        BansPanel.SetCanEdit(CanEdit && Client.CanOpenSection("bans"));
        OnPropertyChanged(nameof(BansPanel));
        return BansPanel;
    }

    private AdministrationParticipantsViewModel GetParticipantsPanel()
    {
        if (ParticipantsPanel is { } existing) return existing;
        var model = new AdministrationParticipantsViewModel(Client, _profileSessionProvider ?? (() => null),
            _lifetime.Token);
        ParticipantsPanel = model;
        OnPropertyChanged(nameof(ParticipantsPanel));
        return model;
    }

    private void UpdateAuditPanelItems()
    {
        if (_snapshot is null) return;
        AdministrationAuditItem Present(AdministrationAuditDto entry) => new(entry,
            entry.ActorName ?? UserName(entry.ActorId), entry.TargetName ?? TargetName(entry.TargetId));

        if (AuditPanel is { } panel)
        {
            var items = _snapshot.Audit.Select(Present).ToArray();
            panel.SetItems(items);
            RecentActions = CanViewAudit ? [.. items.OrderByDescending(item => item.CreatedAtValue).Take(3)] : [];
            return;
        }

        RecentActions = CanViewAudit
            ? [.. _snapshot.Audit.OrderByDescending(entry => entry.CreatedAt).Take(3).Select(Present)]
            : [];
    }

    public bool HasFullAccess => Client.HasFullAccess;
    public bool CanViewAudit => Client.CanOpenSection("audit") && HasFullAccess;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecentActions), nameof(RecentActionsAreToday))]
    public partial IReadOnlyList<AdministrationAuditItem> RecentActions { get; private set; } = [];

    public bool HasRecentActions => RecentActions.Count > 0;
    public bool RecentActionsAreToday =>
        HasRecentActions && RecentActions.All(item => item.CreatedAtValue.LocalDateTime.Date == DateTime.Today);

    public bool CanViewDiagnostics => Client.CanOpenSection("diagnostics");
    public bool CanOpenPanel => Client.CanOpenPanel;
    public bool CanManageRoles => Client.CanManageRoles;

    public bool CanManageServerSettings => Client.CanOpenPanel &&
                                           Client.Permissions.HasFlag(ChannelPermission.ManageServerSettings);

    public bool CanManageServerAbout => Client.CanOpenSection("appearance");
    public bool CanManageServerPassword => Client.CanOpenSection("security");

    public bool CanManageConnectionLinks => Client.CanOpenPanel &&
                                            Client.Permissions.HasFlag(ChannelPermission.ManageConnectionLinks);

    private AutoModerationViewModel GetAutoModeration()
    {
        if (AutoModeration is { } existing) return existing;
        var model = new AutoModerationViewModel(Client, _logger) { SettingsConfirmed = AutoModSettingsConfirmed };
        model.PropertyChanged += OnNestedDraftChanged;
        AutoModeration = model;
        return model;
    }

    private BotIntegrationsViewModel? GetBotIntegrations()
    {
        if (!CanManageIntegrations) return null;
        if (BotIntegrations is { } existing) return existing;
        if (_botApi is null || _textApi is null || _directoryApi is null) return null;
        var model = new BotIntegrationsViewModel(Client, _botApi, _textApi, _directoryApi, _logger, _profileApi)
        {
            InstallationsChanged = BotInstallationsChanged
        };
        model.SetVisible(_visible);
        model.PropertyChanged += OnNestedDraftChanged;
        model.ProposalCountChanged += SetBotProposalCount;
        BotIntegrations = model;
        if (_webhookTab) model.OpenWebhooksCommand.Execute(null);
        OnPropertyChanged(nameof(IntegrationWorkspace));
        return model;
    }

    private Chat.ServerEmojiCatalogViewModel GetEmojiCatalog()
    {
        if (EmojiCatalog is { } existing) return existing;
        var model = new Chat.ServerEmojiCatalogViewModel(Client, _emojiApi);
        EmojiCatalog = model;
        return model;
    }

    private Servers.ServerDetailsViewModel GetBannerPreview()
    {
        if (BannerPreview is { } existing) return existing;
        var model = new Servers.ServerDetailsViewModel((address, ct) => Client.Api.GetServerInfoAsync(address, ct));
        model.PropertyChanged += OnAppearanceArtworkChanged;
        BannerPreview = model;
        return model;
    }

    public event EventHandler? CloseRequested;
    public UnsavedChangesPrompt UnsavedChanges { get; internal set; } = new();
    internal bool CanNavigateFromNotification => _visible && !_disposed && !UnsavedChanges.IsOpen &&
        !IsWorkspaceConfirmationVisible && !NetworkSettings.IsConfirmationVisible;
    public IReadOnlyList<AdministrationSection> Sections { get; }
    public IReadOnlyList<AdministrationNavigationGroup> NavigationGroups { get; }

    [ObservableProperty] public partial AdministrationSection? SelectedSection { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanChangeMetricsCollection))]
    public partial bool HasAdministrationAccess { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanChangeMetricsCollection))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    public partial TextValue Status { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool StatusIsError { get; private set; }

    [ObservableProperty] public partial bool IsWorkspaceConfirmationVisible { get; private set; }

    [ObservableProperty] public partial string ServerName { get; private set; } = string.Empty;
    [ObservableProperty] public partial string ServerVersion { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool PasswordRequired { get; private set; }
    [ObservableProperty] public partial int ChannelCount { get; private set; }
    [ObservableProperty] public partial int ProfileCount { get; private set; }
    [ObservableProperty] public partial int RoleCount { get; private set; }

    public string ServerAddress => Client.Address.ToString();
    public bool CanEdit => HasAdministrationAccess && !IsBusy && !IsNetworkConfirmationOpen && !_disposed;
    public bool HasFeedback => !TextValue.IsEmpty(Status);

    public bool ShowNetwork => SelectedSection?.Id == "network";
    public bool IsNetworkConfirmationOpen => NetworkSettings.IsConfirmationVisible;
    public bool ShowPerformance => SelectedSection?.Id == "performance";
    public bool ShowParticipants => SelectedSection?.Id == "adminParticipants";
    public bool ShowAppearance => SelectedSection?.Id is AppearanceSection or AppearanceAccentsSection;
    public bool ShowDiagnostics => SelectedSection?.Id == "diagnostics";
    public bool ShowServerLogs => SelectedSection?.Id == ServerLogsSection;

    partial void OnSelectedSectionChanged(AdministrationSection? value)
    {
        InvalidateSectionSnapshot();
        _sectionSaveOutcome = null;
        foreach (var section in Sections) section.IsCurrent = ReferenceEquals(section, value);
        UpdateNavigation();
        NotifyRuntimePage();
        foreach (var name in new[]
                 {
                     nameof(ShowNetwork),
                     nameof(ShowPerformance), nameof(ShowParticipants),
                     nameof(ShowAppearance),
                     nameof(ShowDiagnostics), nameof(ShowServerLogs)
                 }) OnPropertyChanged(name);
        IsWorkspaceConfirmationVisible = false;
        CancelStorageCleanup();
        CancelMessageCleanup();
        ConnectionLinksPanel?.SetVisible(value?.Id == "connection");
        ParticipantsPanel?.SetVisible(_visible && value?.Id == "adminParticipants");
        if (value?.Id != "adminParticipants") _loadedSections.Remove("adminParticipants");
        if (value?.Id != "network") _loadedSections.Remove("network");
        LogsPanel?.SetVisible(_visible && value?.Id == ServerLogsSection);
        RefreshSectionCommands();
        if (!ShouldLoadSelectedSection) return;
        if (IsBusy) _sectionLoadPending = true;
        else _ = RunAsync(() => LoadSectionAsync(true));
    }

    private bool ShouldLoadSelectedSection => HasAdministrationAccess &&
                                              SelectedSection is { IsEnabled: true } section &&
                                              (!_loadedSections.Contains(GetLoadSectionId(section.Id)) ||
                                               NeedsPageSettingsLoad);

    private static string GetLoadSectionId(string id) => id == AppearanceAccentsSection ? AppearanceSection : id;

    // A request from a previous visit must not satisfy a later visit to the same page.
    private void InvalidateSectionSnapshot()
    {
        _sectionVisit++;
        if (SelectedSection?.Id is "audit" or "fileLimits") _loadedSections.Remove(SelectedSection.Id);
    }

    private bool CanOpenNavigationSection(string id) => id switch
    {
        "forumLimits" => CanManageServerSettings,
        "integrations" => CanManageIntegrations || CanManageServerSettings,
        AppearanceAccentsSection or AppearanceEmojisSection => Client.CanOpenSection(AppearanceSection),
        ServerLogsSection => Client.CanOpenSection("diagnostics"),
        _ => Client.CanOpenSection(id)
    };

    [RelayCommand]
    private void SelectSection(AdministrationSection? section)
    {
        if (NetworkSettings.IsConfirmationVisible) return;
        if (section is { IsEnabled: true } && Sections.Contains(section)) SelectedSection = section;
    }

    /// <summary>Sets the pending approval count for the current server.</summary>
    internal void SetBotProposalCount(int count)
    {
        if (Sections.FirstOrDefault(x => x.Id == "integrations") is { } section)
            section.PendingApprovals = Client.CanOpenSection("integrations") ? count : 0;
    }

    /// <summary>Updates integration navigation and the open editor from the latest installation list.</summary>
    public void ApplyBotProposalSnapshot(IReadOnlyList<BotInstallationDto> installations)
    {
        SetBotProposalCount(installations.Count(BotIntegrationItem.RequiresApproval));
        BotIntegrations?.ApplyProposalSnapshot(installations);
    }

    /// <summary>Opens the requested proposal in the access editor when it is still current.</summary>
    internal async Task<bool> OpenBotProposalAsync(Guid installationId, string proposedManifestHash,
        Func<bool> isCurrent)
    {
        var previousSection = SelectedSection;
        var section = Sections.FirstOrDefault(x => x is { Id: "integrations", IsEnabled: true });
        if (section is null || !CanManageIntegrations || !CanNavigate()) return false;
        var integrations = GetBotIntegrations();
        if (integrations is null || !await integrations.RefreshForProposalAsync()) return false;
        if (!section.IsEnabled || !CanNavigate()) return false;
        if (!integrations.OpenProposal(installationId, proposedManifestHash)) return false;
        _loadedSections.Add("integrations");
        SelectedSection = section;
        return true;

        bool CanNavigate() => CanNavigateFromNotification && isCurrent() && previousSection == SelectedSection;
    }

    private void OnNetworkSettingsPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(NetworkSettingsViewModel.HasChanges))
        {
            RefreshNavigationDrafts();
            OnPropertyChanged(nameof(HasUnsavedFormChanges));
            OnPropertyChanged(nameof(HasSectionChanges));
        }
        if (args.PropertyName != nameof(NetworkSettingsViewModel.IsConfirmationVisible)) return;

        OnPropertyChanged(nameof(IsNetworkConfirmationOpen));
        OnPropertyChanged(nameof(CanEdit));
    }

    internal void RefreshNavigationAccess()
    {
        HasAdministrationAccess = Client.CanOpenPanel;
        RefreshProfile();
        AutoModeration?.RefreshAccess();
        BotIntegrations?.RefreshAccess();
        OnPropertyChanged(nameof(CanOpenPanel));
        OnPropertyChanged(nameof(HasFullAccess));
        OnPropertyChanged(nameof(CanViewDiagnostics));
        OnPropertyChanged(nameof(CanViewAudit));
        OnPropertyChanged(nameof(CanManageRoles));
        OnPropertyChanged(nameof(CanManageServerSettings));
        OnPropertyChanged(nameof(IntegrationWorkspace));
        NotifyRuntimePage();
        OnPropertyChanged(nameof(CanManageMetricsCollection));
        OnPropertyChanged(nameof(CanChangeMetricsCollection));
        OnPropertyChanged(nameof(CanManageServerAbout));
        OnPropertyChanged(nameof(CanManageServerPassword));
        OnPropertyChanged(nameof(ShowPasswordNetworkWarning));
        OnPropertyChanged(nameof(PasswordNetworkWarning));
        OnPropertyChanged(nameof(CanManageConnectionLinks));
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
        ConnectionLinksPanel?.RefreshAccess();
        LogsPanel?.RefreshAccess();
        AuditPanel?.SetCanEdit(CanEdit && Client.CanOpenSection("audit"));
        if (!Client.CanOpenSection("audit"))
        {
            if (_snapshot is { } snapshot) _snapshot = snapshot with { Audit = [] };
            AuditPanel?.SetItems([]);
        }
        if (!CanViewAudit) RecentActions = [];

        BansPanel?.SetCanEdit(CanEdit && Client.CanOpenSection("bans"));
        if (!Client.CanOpenSection("bans")) BansPanel?.SetItems([]);
        if (!CanManageRoles) RoleCount = 0;
        ParticipantsPanel?.RefreshAccess();
        foreach (var section in Sections)
            section.IsEnabled = HasAdministrationAccess && CanOpenNavigationSection(section.Id);
        UpdateNavigation();
        foreach (var section in Sections.Where(item => !item.IsEnabled))
            _loadedSections.Remove(GetLoadSectionId(section.Id));
        DiscardRestrictedPageDrafts();
        _settingsPages.RemoveWhere(id => !Client.CanOpenSection(id));
        RefreshWorkspaceRows();
        if (SelectedSection is not { IsEnabled: true })
            SelectedSection = Sections.FirstOrDefault(section => section.IsEnabled);
        RefreshFormCommands();
    }

    [RelayCommand]
    private void DismissFeedback()
    {
        Status = string.Empty;
        StatusIsError = false;
    }

    /// <summary>Reads the current profile's permissions and opens its administration section.</summary>
    public async Task InitializeAsync()
    {
        _visible = true;
        if (IsBusy && (ShowParticipants || ShouldLoadSelectedSection)) _sectionLoadPending = true;
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
        BotIntegrations?.SetVisible(true);
        ParticipantsPanel?.SetVisible(ShowParticipants);
        _monitorTimer.Start();
        await RunAsync(async () =>
        {
            await Client.RefreshAccessAsync(_lifetime.Token);
            RefreshNavigationAccess();
            LogsPanel?.SetVisible(_visible && ShowServerLogs);
            if (ShouldLoadSelectedSection) await LoadSectionAsync(true);
        });
    }

    /// <summary>Pauses observation while another editor temporarily covers the workspace.</summary>
    public void Hide(bool preserveParticipantsPage = false)
    {
        UnsavedChanges.CancelFor(this);
        if (!_visible) return;
        _visible = false;
        InvalidateSectionSnapshot();
        RefreshProfile();
        _clipboardContextRevision++;
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
        _sectionLoadPending = false;
        BotIntegrations?.SetVisible(false);
        ParticipantsPanel?.SetVisible(false, preserveParticipantsPage && ShowParticipants);
        _loadedSections.Remove("adminParticipants");
        _loadedSections.Remove("network");
        CancelStorageCleanup();
        CancelMessageCleanup();
        ConnectionLinksPanel?.Hide();
        _monitorTimer.Stop();
        LogsPanel?.SetVisible(false);
    }

    private void ShowClipboardFailure()
    {
        Status = string.Empty;
        StatusIsError = true;
        Status = TextValue.Resource("UiLinkCopyFailed");
    }

    private void ShowClipboardSuccess()
    {
        Status = string.Empty;
        StatusIsError = false;
        Status = TextValue.Resource("UiLinkCopied");
    }

    [RelayCommand]
    public Task RefreshAsync()
    {
        // The integrations editor confirms its own bot and webhook drafts after the access refresh.
        if (!HasSectionChanges) return RunAsync(RefreshWorkspaceAsync);

        IsWorkspaceConfirmationVisible = true;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelWorkspaceAction()
    {
        IsWorkspaceConfirmationVisible = false;
    }

    [RelayCommand]
    private async Task ConfirmWorkspaceActionAsync()
    {
        if (!IsWorkspaceConfirmationVisible) return;
        IsWorkspaceConfirmationVisible = false;
        await RunAsync(RefreshWorkspaceAsync);
    }

    private async Task RefreshWorkspaceAsync()
    {
        var section = SelectedSection;
        var refreshBotDefaults = ShowBotDefaults && HasRuntimeDraft("integrations");
        await Client.RefreshAccessAsync(_lifetime.Token);
        RefreshNavigationAccess();
        if (!ReferenceEquals(SelectedSection, section)) return;
        // The confirmation for a time zone never authorizes discarding an installation or webhook draft.
        if (refreshBotDefaults)
        {
            if (ShowBotDefaults) await LoadRuntimeSettingsAsync(preserveDrafts: false);
            return;
        }
        await LoadSectionAsync();
    }

    private async Task LoadSectionAsync(bool preserveDrafts = false)
    {
        if (!HasAdministrationAccess || SelectedSection is not { IsEnabled: true } selected) return;
        var section = GetLoadSectionId(selected.Id);
        var visit = _sectionVisit;
        switch (section)
        {
            case "overview": await LoadOverviewAsync(); break;
            case "general":
            case "media":
            case "chat":
            case "dataRetention":
            case "network":
                await LoadSettingsAsync(preserveDrafts);
                break;
            case "runtimeSettings":
            case "forumLimits":
                await LoadRuntimeSettingsAsync(preserveDrafts);
                break;
            case "connection": await LoadConnectionAsync(preserveDrafts); break;
            case "roles": await LoadRolesAsync(); break;
            case "bans":
                GetBansPanel();
                await LoadBansAsync();
                break;
            case "adminParticipants":
                var participants = GetParticipantsPanel();
                participants.SetVisible(_visible);
                await participants.LoadAsync();
                break;
            case "automod": await GetAutoModeration().InitializeAsync(preserveDrafts); break;
            case "integrations":
                if (GetBotIntegrations() is { } integrations && (!preserveDrafts || !integrations.IntegrationsLoaded))
                    await integrations.InitializeAsync();
                if (CanManageServerSettings)
                    await LoadRuntimeSettingsAsync(preserveDrafts);
                break;
            case AppearanceSection: await LoadAppearanceAsync(); break;
            case AppearanceEmojisSection: await GetEmojiCatalog().RefreshAsync(); break;
            case "fileLimits": await LoadFilesAsync(preserveDrafts); break;
            case "performance":
            case "diagnostics": await LoadMonitoringAsync(); break;
            case ServerLogsSection: GetLogsPanel()?.SetVisible(_visible); break;
            case "audit":
                EnsureAuditPanel();
                await LoadSnapshotAsync();
                break;
        }

        if (visit == _sectionVisit && !_disposed && !_lifetime.IsCancellationRequested && HasAdministrationAccess &&
            SelectedSection is { IsEnabled: true } current && GetLoadSectionId(current.Id) == section &&
            CanOpenNavigationSection(section) &&
            (section != "adminParticipants" || (_visible && ParticipantsPanel?.HasLoaded == true)) &&
            (section != "network" || NetworkSettings.HasSnapshot))
            _loadedSections.Add(section);
    }

    private async Task LoadOverviewAsync()
    {
        var info = await Client.Api.GetServerInfoAsync(Client.Address, _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !HasAdministrationAccess) return;
        ServerName = info.Name;
        ServerVersion = info.Version ?? string.Empty;
        _ = GetBannerPreview().LoadAsync(Client.Address, info);
        _supportsBots = info.BotSchemaVersion == BotFeatures.SchemaVersion &&
                        info.Capabilities.Contains("bots", StringComparer.Ordinal);
        PasswordRequired = info.PasswordRequired;
        if (CanManageConnectionLinks)
        {
            var result = await Client.ExecuteAsync(
                (api, address, token, ct) => api.GetConnectionLinkAsync(address, token, ct), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanManageConnectionLinks) return;
            ConnectionLink = result.Link;
        }

        if (Client.HasFullAccess) await LoadSnapshotAsync();
        if (Client.CanManageRoles)
        {
            var roles = await Client.ExecuteAsync(
                (api, address, token, ct) => api.GetAdminRolesAsync(address, token, ct),
                _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanManageRoles) return;
            RoleCount = roles.Count;
        }
    }

    private async Task LoadSnapshotAsync()
    {
        var lifetimeToken = _lifetime.Token;
        var snapshot = await Client.ExecuteAsync(
            (api, address, accessToken, ct) => api.GetAdministrationSnapshotAsync(address, accessToken, ct),
            lifetimeToken);
        if (_disposed || lifetimeToken.IsCancellationRequested) return;
        var canViewAudit = Client.CanOpenSection("audit");
        _snapshot = canViewAudit ? snapshot : snapshot with { Audit = [] };
        ChannelCount = _snapshot.Channels.Count;
        ProfileCount = _snapshot.Users.Count;
        if (Roles.Count > 0)
        {
            OnPropertyChanged(nameof(RoleRows));
            OnPropertyChanged(nameof(RoleMembersTitle));
            OnPropertyChanged(nameof(RoleMembers));
            OnPropertyChanged(nameof(HasRoleMembers));
        }
        UpdateAuditPanelItems();
    }

    private async Task RunAsync(Func<Task> action, bool saved = false, Action<TextValue>? onFailure = null)
    {
        if (_disposed || IsBusy) return;
        IsBusy = true;
        Status = string.Empty;
        StatusIsError = false;
        try
        {
            await action();
            if (saved && !StatusIsError && TextValue.IsEmpty(Status)) Status = TextValue.Resource("UiChangesSaved");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "server administration");
            StatusIsError = true;
            var failure = exception is AppApiException
            {
                ServerCode: ApiErrorCodes.StorageDiskLow or
                ApiErrorCodes.SQLiteCompactionBusy or ApiErrorCodes.SQLiteCompactionInsufficientSpace
            }
                ? ModerationFeedback.ForException(exception, "AdminFailed")
                : TextValue.Resource(exception is AppApiException { StatusCode: 409 }
                    ? "AdminConflict"
                    : "AdminFailed");
            if (onFailure is null) Status = failure;
            else onFailure(failure);
        }
        finally
        {
            RefreshNavigationAccess();
            IsBusy = false;
            ConnectionLinksPanel?.RefreshAccess();
            if (_sectionLoadPending)
            {
                _sectionLoadPending = false;
                if (_visible && ShouldLoadSelectedSection)
                    _ = RunAsync(() => LoadSectionAsync(true));
            }
        }
    }

    private void OnMonitorTick(object? sender, EventArgs e) =>
        UiEvent.Observe(RefreshMonitorAsync());

    private async Task RefreshMonitorAsync()
    {
        if (!_visible || IsBusy || _monitorRefreshing) return;
        _monitorRefreshing = true;
        try
        {
            await Client.RefreshAccessAsync(_lifetime.Token);
            RefreshNavigationAccess();
            if (NeedsPageSettingsLoad) await RunAsync(() => LoadSectionAsync(true));
            if (AutoRefresh && (ShowPerformance || ShowDiagnostics)) await LoadMonitoringAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "administration access and monitoring refresh");
            StatusIsError = true;
            Status = TextValue.Resource("AdminFailed");
        }
        finally
        {
            _monitorRefreshing = false;
        }
    }

    private void OnClientStateChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) RefreshNavigationAccess();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        NetworkSettings.PropertyChanged -= OnNetworkSettingsPropertyChanged;
        if (_metricsDestinationPicker is { } picker) ClearMetricsDestinationPicker(picker);
        if (AutoModeration is { } autoModeration)
        {
            autoModeration.PropertyChanged -= OnNestedDraftChanged;
            autoModeration.Dispose();
        }

        ConnectionLinksPanel?.Dispose();
        if (BotIntegrations is { } integrations)
        {
            integrations.ProposalCountChanged -= SetBotProposalCount;
            integrations.PropertyChanged -= OnNestedDraftChanged;
            integrations.Dispose();
        }
        EmojiCatalog?.Dispose();
        AppearanceArtwork = ServerAppearanceArtworkPreview.Empty;
        ClearBannerDraft();
        ClearCoverDraft();
        if (BannerPreview is { } bannerPreview)
        {
            bannerPreview.PropertyChanged -= OnAppearanceArtworkChanged;
            bannerPreview.Dispose();
        }

        _monitorTimer.Tick -= OnMonitorTick;
        LogsPanel?.Dispose();
        AuditPanel?.SetItems([]);
        BansPanel?.SetItems([]);
        ParticipantsPanel?.Dispose();
        Client.StateChanged -= OnClientStateChanged;
        foreach (var permission in RolePermissions) permission.PropertyChanged -= OnRolePermissionChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        NewPassword = string.Empty;
    }
}
