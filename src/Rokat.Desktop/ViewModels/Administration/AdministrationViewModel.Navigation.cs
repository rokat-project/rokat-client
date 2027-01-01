using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Maps the server's independent permission and draft scopes to the sidebar and page tabs.</summary>
public sealed partial class AdministrationViewModel
{
    private bool _passwordTab;
    private bool _webhookTab;

    [ObservableProperty] public partial bool IsPasswordEditorOpen { get; set; }
    public bool ShowPasswordVisibilityHelp => Client.SupportsNetwork && !ShowPasswordNetworkWarning;
    public TextValue PublicLinkHelp => TextValue.Resource(string.IsNullOrEmpty(ServerName) ? "ConnectionLinkPublicHelp"
        : PasswordRequired ? "AdminOverviewPassword" : "AdminOverviewOpen");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavigationInitials))]
    public partial ProfileDto? NavigationProfile { get; private set; }

    [ObservableProperty] public partial AvatarImageItem? NavigationAvatar { get; private set; }
    public string NavigationInitials => DisplayNameInitials.FromDisplayName(NavigationProfile?.DisplayName ?? string.Empty);

    private void RefreshProfile()
    {
        var session = _visible && HasAdministrationAccess ? _profileSessionProvider?.Invoke() : null;
        NavigationProfile = session?.Profile;
        NavigationAvatar = NavigationProfile is null ? null : session?.SelfAvatar;
    }

    [ObservableProperty] public partial AdministrationPage? CurrentPage { get; private set; }

    public bool ShowConnectionPassword => CanManageServerPassword && (_passwordTab || !CanManageConnectionLinks);
    public bool ShowConnectionLinks => CanManageConnectionLinks && !ShowConnectionPassword;

    private IReadOnlyList<AdministrationNavigationGroup> CreateNavigationGroups()
    {
        var sections = Sections.ToDictionary(section => section.Id);
        AdministrationTab Tab(string id, string? name = null, AdministrationPane pane = AdministrationPane.Default) =>
            new(sections[id], name, pane);
        AdministrationPage Page(string id) => new(null, Tab(id));

        return
        [
            new("UiServer",
                Page("overview"),
                new(null, Tab("general", "UiServer"), Tab("forumLimits", "ChannelAdminUxTypeForum")),
                new("UiAppearance", Tab(AppearanceSection), Tab(AppearanceAccentsSection), Tab(AppearanceEmojisSection)),
                new(null, Tab("media", "AdminMediaMainTab"), Tab("runtimeSettings")),
                new(null, Tab("integrations", "BotWorkspaceBots", AdministrationPane.Bots),
                    Tab("integrations", "BotWebhooks", AdministrationPane.Webhooks)),
                Page("network")),
            new("AdminGroupMembers",
                Page("adminParticipants"),
                Page("roles"),
                new(null, Tab("connection", "UiLinks", AdministrationPane.Links),
                    Tab("connection", "AdminTabPassword", AdministrationPane.Password)),
                new("AdminPageModeration", Tab("bans"), Tab("automod", "AdminAutoMod", AdministrationPane.Rules),
                    Tab("automod", "AdminTabEvents", AdministrationPane.Journal))),
            new("AdminGroupState",
                new("AdminPageStorage", Tab("fileLimits", "AdminFileWorkspace", AdministrationPane.Limits),
                    Tab("fileLimits", "AdminTabUploads", AdministrationPane.Uploads),
                    Tab("dataRetention", "AdminTabRetention")),
                new("UiDiagnostics", Tab("performance"), Tab("diagnostics"), Tab(ServerLogsSection, "UiServerLogs")),
                Page("audit"))
        ];
    }

    private void UpdateNavigation()
    {
        if (!CanManageServerPassword) _passwordTab = IsPasswordEditorOpen = false;
        OnPropertyChanged(nameof(ShowConnectionPassword));
        OnPropertyChanged(nameof(ShowConnectionLinks));
        AdministrationPage? currentPage = null;
        foreach (var group in NavigationGroups)
            foreach (var page in group.Pages)
            {
                foreach (var tab in page.Tabs)
                {
                    tab.IsEnabled = tab.Section.IsEnabled && tab.Pane switch
                    {
                        AdministrationPane.Links => CanManageConnectionLinks,
                        AdministrationPane.Password => CanManageServerPassword,
                        _ => true
                    };
                    tab.IsCurrent = tab.Section.IsCurrent && tab.Pane switch
                    {
                        AdministrationPane.Bots => !_webhookTab,
                        AdministrationPane.Webhooks => _webhookTab,
                        AdministrationPane.Rules => AutoModeration?.JournalPane != true,
                        AdministrationPane.Journal => AutoModeration?.JournalPane == true,
                        AdministrationPane.Links => ShowConnectionLinks,
                        AdministrationPane.Password => ShowConnectionPassword,
                        AdministrationPane.Limits => ShowFileLimits,
                        AdministrationPane.Uploads => ShowFileUploads,
                        _ => true
                    };
                }

                page.UpdateTarget();
                if (page.IsCurrent) currentPage = page;
            }

        CurrentPage = currentPage;
    }

    [RelayCommand]
    private void SelectTab(AdministrationTab? tab)
    {
        if (!CanEdit || tab is not { IsEnabled: true, IsCurrent: false } ||
            CurrentPage?.Tabs.Contains(tab) != true) return;
        if (tab.Pane is AdministrationPane.Limits or AdministrationPane.Uploads)
            SelectStoragePane(tab.Pane == AdministrationPane.Uploads);
        SelectSection(tab.Section);
        if (SelectedSection != tab.Section) return;

        switch (tab.Pane)
        {
            case AdministrationPane.Links:
            case AdministrationPane.Password:
                _passwordTab = tab.Pane == AdministrationPane.Password;
                UpdateNavigation();
                RefreshSectionCommands();
                break;
            case AdministrationPane.Bots:
            case AdministrationPane.Webhooks:
                SelectIntegrationPane(tab.Pane == AdministrationPane.Webhooks);
                break;
            case AdministrationPane.Rules: AutoModeration?.ShowRulesCommand.Execute(null); break;
            case AdministrationPane.Journal: AutoModeration?.ShowJournalCommand.Execute(null); break;
        }
    }

    private void SelectIntegrationPane(bool webhooks)
    {
        IsWorkspaceConfirmationVisible = false;
        _webhookTab = webhooks;
        if (BotIntegrations is { } integrations)
        {
            if (webhooks) integrations.OpenWebhooksCommand.Execute(null);
            else integrations.OpenBotsCommand.Execute(null);
        }
        UpdateNavigation();
        NotifyRuntimePage();
        RefreshSectionCommands();
    }

    private void SelectStoragePane(bool uploads)
    {
        if (ShowFileUploads == uploads) return;
        ShowFileUploads = uploads;
        // Both tabs share one section, so returning to the summary need not change SelectedSection.
        if (!uploads && SelectedSection?.Id == "fileLimits")
            _ = RunAsync(() => LoadSectionAsync(preserveDrafts: true));
    }

    internal void OpenDraft(AdministrationSection section)
    {
        if (!section.HasDraft || !section.IsEnabled || !CanEdit) return;
        if (section.Id == AppearanceSection && !IsCoverColorInvalid &&
            (IsLightAccentInvalid || IsDarkAccentInvalid || SelectedSection?.Id == AppearanceAccentsSection))
            section = Sections.First(item => item.Id == AppearanceAccentsSection);
        if (section.Id == "fileLimits") SelectStoragePane(false);
        SelectSection(section);
        if (section.Id == "automod") AutoModeration?.ResumeDraft();
        if (section.Id == "integrations")
        {
            if (HasRuntimeDraft("integrations"))
            {
                SelectIntegrationPane(false);
                if (BotIntegrations is { ShowBotEditor: true } editor) editor.BackToIntegrationListCommand.Execute(null);
            }
            else BotIntegrations?.ResumeDraft();
        }
        UpdateNavigation();
        RefreshSectionCommands();
    }
}
