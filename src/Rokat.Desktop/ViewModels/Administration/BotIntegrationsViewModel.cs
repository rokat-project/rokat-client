using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns external installation consent and local integration administration for one profile context.</summary>
public sealed partial class BotIntegrationsViewModel : ObservableObject, IDisposable
{
    private readonly BotAccessSelection _access = new();
    private readonly AdministrationClient _client;
    private readonly IBotApi _api;
    private readonly ITextChannelApi _text;
    private readonly IAppApi _directory;
    private readonly IProfileApi? _profiles;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly BotIntentPoller _poller;
    private readonly BotMutationAttempts _attempts = new();
    private IReadOnlyList<ChannelSummary> _availableChannels = [];
    private IReadOnlyDictionary<Guid, string> _profileNames = new Dictionary<Guid, string>();
    private Guid? _requestedInstallation;
    private bool _disposed;
    private bool _visible;
    private long _visibilityRevision;
    private bool _applying;
    private BotEditorState? _savedEditor;

    public BotIntegrationsViewModel(AdministrationClient client, IBotApi api, ITextChannelApi text, IAppApi directory,
        ILogger logger, IProfileApi? profiles = null)
    {
        _client = client;
        _api = api;
        _text = text;
        _directory = directory;
        _logger = logger;
        _profiles = profiles;
        _poller = new BotIntentPoller(CanPollIntent, PollIntentAsync, ShowError);
    }

    private IReadOnlyList<BotInstallationDto>? _pendingProposalSnapshot;
    internal Action? InstallationsChanged { get; init; }
    internal event Action<int>? ProposalCountChanged;
    public ObservableCollection<BotIntegrationItem> Integrations { get; } = [];
    public ObservableCollection<BotPermissionChoice> Permissions => _access.Permissions;
    public ObservableCollection<BotChannelChoice> Channels => _access.Channels;
    public bool CanManage => !_disposed && _client.CanOpenSection("integrations");
    public bool CanEdit => CanManage && !IsBusy;
    public bool HasIntegrations => Integrations.Count > 0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoIntegrations), nameof(ShowInitialIntegrationLoadError), nameof(IsIntegrationListStale))]
    public partial bool IntegrationsLoaded { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoIntegrations), nameof(ShowInitialIntegrationLoadError), nameof(IsIntegrationListStale))]
    private partial bool IntegrationLoadFailed { get; set; }

    public bool ShowNoIntegrations => IntegrationsLoaded && !HasIntegrations && !IsBusy && !IntegrationLoadFailed;
    public bool ShowInitialIntegrationLoadError => !IntegrationsLoaded && IntegrationLoadFailed && !IsBusy;
    public bool IsIntegrationListStale => IntegrationsLoaded && IntegrationLoadFailed;
    public bool HasIntent => Intent is not null;
    public bool CanConsent => CanEdit && Intent?.State == "PendingConsent";
    public bool CanCancelIntent => CanEdit && Intent?.State is "PendingConsent" or "Connecting";
    public bool HasSelected => SelectedIntegration is not null && Intent is null;
    public bool HasManifest => Manifest is not null;
    public bool HasProposal => HasSelected && SelectedIntegration?.Source.ProposedManifest is not null;

    public BotManifestDto? Manifest => Intent?.Manifest ?? SelectedIntegration?.Source.ProposedManifest ??
        SelectedIntegration?.Source.Manifest;

    public string ApplicationOrigin => Intent?.ApplicationOrigin ?? SelectedIntegration?.Origin ?? string.Empty;
    public string ApplicationName => Manifest?.Name ?? string.Empty;
    public string Developer => Manifest?.Developer ?? string.Empty;
    public string Description => Manifest?.Description ?? string.Empty;
    public string ConfigurationVersion => Manifest?.Version ?? string.Empty;
    public IReadOnlyList<BotCommandDefinitionDto> Commands => Manifest?.Commands ?? [];

    public string InstalledAt => SelectedIntegration?.Source.InstalledAt.ToLocalTime().ToString("g", Strings.Culture) ??
                                 string.Empty;

    public string InstalledBy => SelectedIntegration?.Source is { } source
        ? _profileNames.GetValueOrDefault(source.InstalledBy) ?? Strings.Get("UnknownAuthor")
        : string.Empty;

    public string LastActivity =>
        SelectedIntegration?.Source.LastActivityAt?.ToLocalTime().ToString("g", Strings.Culture) ?? "—";

    public string IntentDeadline => Intent?.ExpiresAt.ToLocalTime().ToString("T", Strings.Culture) ?? string.Empty;
    public bool HasError => !TextValue.IsEmpty(Error);
    public TextValue IntentState => TextValue.Resource("BotIntent" + Intent?.State);
    public TextValue IntegrationState => SelectedIntegration?.Status ?? string.Empty;
    public bool IsDisabled => SelectedIntegration?.Source.State == "Disabled";

    public bool CanSaveProfile => CanEdit && HasSelected && HasLocalProfileChanges &&
                                  !string.IsNullOrWhiteSpace(DisplayName) && IsValidNamespace;

    public bool CanApprove => CanConsent && !string.IsNullOrWhiteSpace(DisplayName) && IsValidNamespace;

    public bool CanSaveAccess => CanEdit && HasSelected && HasAccessChanges;
    public bool HasCommands => Commands.Count > 0;

    private bool HasLocalProfileChanges => SelectedIntegration?.Source is { } source &&
                                           (DisplayName.Trim() != source.DisplayName ||
                                            CommandNamespace != source.CommandNamespace);

    private bool HasAccessChanges => SelectedIntegration?.Source is { } source &&
                                     (HasProposal || !_access.SelectedPermissions().ToHashSet().SetEquals(source.Permissions) ||
                                      !_access.SelectedChannels().ToHashSet().SetEquals(source.ChannelIds) ||
                                      !SelectedManageableRoles().ToHashSet().SetEquals(source.ManageableRoleIds ?? []));

    private bool IsValidNamespace =>
        BotIntegrationPresentation.IsValidNamespace(CommandNamespace);

    public bool HasNamespaceError => CommandNamespace.Length > 0 && !IsValidNamespace;

    public bool CanLoad => CanEdit && HasValidInstallationUrl;

    private bool HasValidInstallationUrl => InstallationUrl.Trim().Length <= 4096 &&
                                            Uri.TryCreate(InstallationUrl.Trim(), UriKind.Absolute, out var uri) &&
                                            BotServiceAddressPolicy.IsSupportedEndpoint(uri);

    public bool HasDraftChanges => HasIntegrationDraftChanges || HasWebhookDraftChanges;

    private bool HasIntegrationDraftChanges => HasManifest && (ProfileEdited || AccessEdited);

    public bool HasStatus => !TextValue.IsEmpty(Status);
    public bool HasFeedback => IsBusy || HasError || HasStatus || HasPendingEditorDiscard;
    [RelayCommand]
    private void DismissStatus() => Status = string.Empty;

    [RelayCommand]
    private void DismissError() => Error = string.Empty;
    public bool HasInstallationUrlError => InstallationUrl.Length > 0 && !HasValidInstallationUrl;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstallationLoadError))]
    public partial TextValue InstallationLoadError { get; private set; } = string.Empty;
    public bool HasInstallationLoadError => !TextValue.IsEmpty(InstallationLoadError);

    public string ProposalSummary => !HasProposal || SelectedIntegration is null
        ? string.Empty
        : string.Join(Environment.NewLine, BotIntegrationPresentation.DescribeProposal(SelectedIntegration.Source));

    [ObservableProperty] public partial string InstallationUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial string CommandNamespace { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool PendingDelete { get; private set; }
    [ObservableProperty] public partial TextValue Error { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue Status { get; private set; } = string.Empty;
    [ObservableProperty] public partial BotInstallationIntentDto? Intent { get; private set; }
    [ObservableProperty] public partial BotIntegrationItem? SelectedIntegration { get; set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(InstallationUrl):
                InstallationLoadError = string.Empty;
                RefreshPresentation();
                break;
            case nameof(DisplayName) or nameof(CommandNamespace) or nameof(IsBusy):
                RefreshPresentation();
                break;
            case nameof(Error):
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(HasFeedback));
                break;
            case nameof(Status):
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(HasFeedback));
                break;
            case nameof(Intent):
                UpdatePolling();
                break;
            case nameof(HasPendingEditorDiscard):
                OnPropertyChanged(nameof(HasFeedback));
                break;
            case nameof(WebhookIssuedEndpoint):
                OnPropertyChanged(nameof(HasWebhookEndpoint));
                if (_writeClipboardText is not null) CopyWebhookEndpointCommand.NotifyCanExecuteChanged();
                break;
            case nameof(WebhookName) or nameof(WebhookChannel) or nameof(WebhookEnabled)
                or nameof(WebhookAllowFiles) or nameof(WebhookAllowRichContent) or nameof(WebhookAllowMentions):
                RefreshWebhookDraftState();
                break;
            case nameof(WebhooksLoaded):
                OnPropertyChanged(nameof(ShowNoWebhooks));
                break;
            case nameof(IsWebhookWorkspace) or nameof(IsWebhookEditorOpen):
                _webhookAvatarOperationRevision++;
                NotifyWorkspace();
                break;
            case nameof(IsBotEditorOpen) or nameof(BotEditorTab):
                NotifyWorkspace();
                break;
        }

        base.OnPropertyChanged(e);
    }

    /// <summary>Loads the server-confirmed list and channels without requiring another administrative credential.</summary>
    [RelayCommand]
    public Task InitializeAsync()
    {
        return QueueEditorChange(() => _ = InitializeCoreAsync(discardDrafts: true), HasDraftChanges)
            ? Task.CompletedTask
            : InitializeCoreAsync(discardDrafts: false);
    }

    /// <summary>Fetches a fresh proposal without replacing unsaved edits.</summary>
    internal async Task<bool> RefreshForProposalAsync()
    {
        if (!CanEdit) return false;
        if (!IntegrationsLoaded)
        {
            await InitializeCoreAsync(false);
            return IntegrationsLoaded && !IntegrationLoadFailed && CanEdit;
        }
        var refreshed = false;
        await RunAsync(async ct =>
        {
            var installations = await ExecuteAsync((address, token, cancel) =>
                _api.GetBotIntegrationsAsync(address, token, cancel), ct);
            _pendingProposalSnapshot ??= installations;
            refreshed = true;
        });
        return refreshed;
    }

    private Task InitializeCoreAsync(bool discardDrafts)
    {
        return RunAsync(async ct =>
        {
            var listUpdated = false;
            try
            {
                var integrations = await ExecuteAsync((address, token, cancel) =>
                    _api.GetBotIntegrationsAsync(address, token, cancel), ct);
                var bootstrap = await _client.ExecuteAsync((_, address, token, cancel) =>
                    _text.GetBootstrapAsync(address, token, cancel), ct);
                var roles = await ExecuteAsync((address, token, cancel) =>
                    _api.GetBotAssignableRolesAsync(address, token, cancel), ct);
                var directory = await _client.ExecuteAsync((_, address, token, cancel) =>
                    _directory.GetMembersAsync(address, token, cancel), ct);

                // Wait for both editors' replacement data before discarding a confirmed draft.
                var webhooks = discardDrafts ? await ReadWebhooksAsync(ct) : null;
                if (!CanManage) return;
                _availableChannels = (ChannelSummary[])[.. bootstrap.Channels
                    .Where(channel => channel is { CanRead: true, IsArchived: false, Type: not ChannelType.ForumPost })];
                _grantRoles = roles;
                _profileNames = directory.Groups.SelectMany(group => group.Members).DistinctBy(member => member.UserId)
                    .ToDictionary(member => member.UserId, member => member.DisplayName);
                if (discardDrafts) DiscardDrafts();
                ApplyList(integrations);
                IntegrationLoadFailed = false;
                IntegrationsLoaded = true;
                listUpdated = true;
                if (Manifest is not null) ApplyEditor();
                if (webhooks is not null) ApplyWebhooks(webhooks);
                else
                {
                    PopulateWebhookChannels();
                    await RefreshWebhooksAsync(ct);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (!listUpdated && CanManage) IntegrationLoadFailed = true;
                throw;
            }
        });
    }

    /// <summary>Opens the owning integration when an administrator opens its settings.</summary>
    public void SelectInstallation(Guid id)
    {
        IsWebhookWorkspace = false;
        IsBotEditorOpen = true;
        BotEditorTab = "overview";
        _requestedInstallation = id;
        Intent = null;
        if (Integrations.FirstOrDefault(candidate => candidate.Id == id) is { } item) SelectedIntegration = item;
        else _ = InitializeAsync();
    }

    /// <summary>Restores editable local fields and grant choices from the last server-confirmed snapshot.</summary>
    public void DiscardDrafts()
    {
        CancelEditorDiscard();
        ApplyEditor();
        ApplyWebhookEditor(SelectedWebhook);
    }

    /// <summary>Stops polling when hidden while retaining the consent draft for the same server profile.</summary>
    public void SetVisible(bool visible)
    {
        if (_visible != visible) _visibilityRevision++;
        _visible = visible;
        if (!visible)
        {
            CancelEditorDiscard();
            HideWebhookEndpoint();
            ClearWebhookAvatar();
        }

        UpdatePolling();
        if (visible && CanManage) _ = LoadWebhookAvatarAsync(SelectedWebhook?.Source);
    }

    /// <summary>Clears sensitive server projections when profile permissions are revoked.</summary>
    public void RefreshAccess()
    {
        if (!CanManage)
        {
            _pendingProposalSnapshot = null;
            ProposalCountChanged?.Invoke(0);
            CancelEditorDiscard();
            _poller.Stop();
            IntegrationsLoaded = IntegrationLoadFailed = WebhooksLoaded = false;
            Integrations.Clear();
            SelectedIntegration = null;
            Intent = null;
            Permissions.Clear();
            Channels.Clear();
            Webhooks.Clear();
            SelectedWebhook = null;
            HideWebhookEndpoint();
            ManageableRoles.Clear();
            _grantRoles = [];
            DisplayName = CommandNamespace = string.Empty;
            IsBotEditorOpen = false;
            IsWebhookEditorOpen = false;
        }
        else
        {
            UpdatePolling();
        }

        RefreshPresentation();
    }

    [RelayCommand]
    private void AddNew()
    {
        if (!CanEdit) return;
        if (QueueEditorChange(ResetIntegrationEditor, HasIntegrationDraftChanges)) return;
        ResetIntegrationEditor();
    }

    private void ResetIntegrationEditor()
    {
        IsWebhookWorkspace = false;
        IsBotEditorOpen = true;
        BotEditorTab = "overview";
        _savedEditor = null;
        SelectedIntegration = null;
        Intent = null;
        Permissions.Clear();
        Channels.Clear();
        _attempts.Remove("create");
        DisplayName = CommandNamespace = string.Empty;
        Error = string.Empty;
        RefreshPresentation();
    }

    [RelayCommand]
    private Task LoadConfigurationAsync()
    {
        return QueueEditorChange(() => _ = LoadConfigurationCoreAsync(), HasIntegrationDraftChanges)
            ? Task.CompletedTask
            : LoadConfigurationCoreAsync();
    }

    private Task LoadConfigurationCoreAsync()
    {
        return RunAsync(async ct =>
        {
            var url = InstallationUrl.Trim();
            InstallationLoadError = string.Empty;
            if (!HasValidInstallationUrl)
            {
                Error = TextValue.Resource("BotErrorBotConfigurationUrlInvalid");
                return;
            }

            var request = new CreateBotInstallationRequest(
                _attempts.GetOrCreate("create", url, RokatDesktopJsonContext.Default.String), url);
            BotInstallationIntentDto intent;
            try
            {
                intent = await ExecuteAsync((a, t, c) => _api.CreateBotInstallationAsync(a, t, request, c), ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.WriteSafeFailure(exception, "bot installation");
                InstallationLoadError = InstallationFailureMessage(exception);
                return;
            }

            _applying = true;
            try
            {
                SelectedIntegration = null;
            }
            finally
            {
                _applying = false;
            }

            Intent = intent;
            ApplyEditor();
        });
    }

    internal static TextValue InstallationFailureMessage(Exception exception) => TextValue.Resource(exception switch
    {
        AppApiException { ServerCode: "BotPublicServerOriginRequired" } => "BotPublicServerOriginRequired",
        AppApiException { ServerCode: "BotConfigurationUrlInvalid" } => "BotErrorBotConfigurationUrlInvalid",
        AppApiException { ServerCode: "BotConfigurationInvalid" } => "BotErrorBotConfigurationInvalid",
        AppApiException { ServerCode: "BotSchemaUnsupported" } => "BotErrorBotSchemaUnsupported",
        AppApiException { ServerCode: "BotApiVersionUnsupported" } => "BotErrorBotApiVersionUnsupported",
        AppApiException { ServerCode: "BotServiceUnavailable" } => "BotServiceUnavailable",
        AppApiException { ServerCode: "ServerIdentityMismatch" } => "BotIdentityChanged",
        AppApiException { Code: AppApiError.Timeout } => "ConnectionError_Timeout",
        AppApiException { Code: AppApiError.Unreachable } => "ConnectionError_Unreachable",
        AppApiException { IsRateLimited: true } => "ConnectionError_RateLimited",
        AppApiException { StatusCode: 409 } => "BotInstallationConflict",
        _ => "BotInstallationLoadFailed"
    });

    [RelayCommand]
    private Task ApproveAsync()
    {
        return RunAsync(async ct =>
        {
            if (Intent is not { State: "PendingConsent" } intent) return;
            var submitted = CaptureEditor();
            var (displayName, commandNamespace, permissions, channels, manageableRoleIds) = submitted;
            var name = displayName.Trim();
            var id = _attempts.GetOrCreate("approve", new BotApprovalRequestFingerprint(intent.Id, intent.Version,
                    intent.ManifestHash, permissions, channels, name, commandNamespace, manageableRoleIds),
                RokatDesktopJsonContext.Default.BotApprovalRequestFingerprint);
            var request = new ApproveBotInstallationRequest(id, intent.Version, intent.ManifestHash, permissions,
                channels,
                name,
                commandNamespace, manageableRoleIds);
            Intent = await ExecuteAsync((a, t, c) => _api.ApproveBotInstallationAsync(a, t, intent.Id, request, c), ct);
            _savedEditor = submitted;
            RefreshPresentation();
        });
    }

    [RelayCommand]
    private Task CancelInstallationAsync()
    {
        return RunAsync(async ct =>
        {
            if (Intent is not { } intent) return;
            var request =
                new BotInstallationMutationRequest(_attempts.GetOrCreate("cancel",
                        new BotInstallationVersionFingerprint(intent.Id, intent.Version),
                        RokatDesktopJsonContext.Default.BotInstallationVersionFingerprint),
                    intent.Version);
            Intent = await ExecuteAsync((a, t, c) => _api.CancelBotInstallationAsync(a, t, intent.Id, request, c), ct);
            ApplyEditor();
        });
    }

    [RelayCommand]
    private Task SaveProfileAsync()
    {
        return RunAsync(async ct =>
        {
            if (SelectedIntegration?.Source is not { } source || Intent is not null) return;
            var name = DisplayName.Trim();
            var commandNamespace = CommandNamespace;
            var permissionDraft = _access.Draft(source);
            var channelDraft = _access.SelectedChannels();
            var roleDraft = SelectedManageableRoles();
            var request = new UpdateBotLocalProfileRequest(
                _attempts.GetOrCreate("profile", new BotLocalProfileFingerprint(source.Id, source.ProfileVersion, name,
                        commandNamespace), RokatDesktopJsonContext.Default.BotLocalProfileFingerprint),
                source.ProfileVersion, name, commandNamespace);
            SetSelected(await ExecuteAsync((a, t, c) => _api.UpdateBotLocalProfileAsync(a, t, source.Id, request, c),
                ct));
            _access.Restore(permissionDraft);
            foreach (var channel in Channels) channel.Selected = channelDraft.Contains(channel.Id);
            ApplyRoleEditor(roleDraft);
            Status = TextValue.Resource("UiChangesSaved");
            RefreshPresentation();
        });
    }

    [RelayCommand]
    private Task SaveAccessAsync()
    {
        return RunAsync(async ct =>
        {
            if (SelectedIntegration?.Source is not { } source || Intent is not null) return;
            var permissions = _access.SelectedPermissions();
            var channels = _access.SelectedChannels();
            var nameDraft = DisplayName;
            var namespaceDraft = CommandNamespace;
            var hash = source.ProposedManifestHash ?? string.Empty;
            var manageableRoleIds = SelectedManageableRoles();
            var request = new UpdateBotInstallationRequest(
                _attempts.GetOrCreate("access", new BotAccessFingerprint(source.Id, source.Version, hash, permissions,
                        channels, manageableRoleIds), RokatDesktopJsonContext.Default.BotAccessFingerprint),
                source.Version, hash, permissions, channels, manageableRoleIds);
            SetSelected(
                await ExecuteAsync((a, t, c) => _api.UpdateBotIntegrationAsync(a, t, source.Id, request, c), ct));
            DisplayName = nameDraft;
            CommandNamespace = namespaceDraft;
            Status = TextValue.Resource("UiChangesSaved");
        });
    }

    [RelayCommand]
    private Task RefreshConfigurationAsync()
    {
        return MutateAsync("configuration", _api.RefreshBotConfigurationAsync);
    }

    [RelayCommand]
    private Task EnableAsync()
    {
        return MutateAsync("enable", _api.EnableBotIntegrationAsync);
    }

    [RelayCommand]
    private Task DisableAsync()
    {
        return MutateAsync("disable", _api.DisableBotIntegrationAsync);
    }

    [RelayCommand]
    private void Delete()
    {
        if (CanEdit && HasSelected) PendingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        PendingDelete = false;
    }

    [RelayCommand]
    private Task ConfirmDeleteAsync()
    {
        return RunAsync(async ct =>
        {
            if (!PendingDelete || SelectedIntegration?.Source is not { } source) return;
            var request =
                new BotInstallationMutationRequest(_attempts.GetOrCreate("delete",
                        new BotInstallationVersionFingerprint(source.Id, source.Version),
                        RokatDesktopJsonContext.Default.BotInstallationVersionFingerprint),
                    source.Version);
            await _client.ExecuteAsync((_, a, t, c) => _api.DeleteBotIntegrationAsync(a, t, source.Id, request, c), ct);
            _savedEditor = null;
            var row = Integrations.FirstOrDefault(item => item.Id == source.Id);
            if (row is not null) Integrations.Remove(row);
            if (_pendingProposalSnapshot is { } queued)
                _pendingProposalSnapshot = (BotInstallationDto[])[.. queued.Where(bot => bot.Id != source.Id)];
            NotifyProposalCount();
            SelectedIntegration = null;
            PendingDelete = false;
            IsBotEditorOpen = false;
            RefreshPresentation();
            InstallationsChanged?.Invoke();
        });
    }

    private Task MutateAsync(string operation,
        Func<Uri, string, Guid, BotInstallationMutationRequest, CancellationToken, Task<BotInstallationDto>> action)
    {
        return RunAsync(async ct =>
        {
            if (SelectedIntegration?.Source is not { } source) return;
            var nameDraft = DisplayName;
            var namespaceDraft = CommandNamespace;
            var permissionDraft = _access.Draft(source);
            var channelDraft = _access.SelectedChannels();
            var roleDraft = SelectedManageableRoles();
            var request = new BotInstallationMutationRequest(_attempts.GetOrCreate(operation,
                new BotInstallationVersionFingerprint(source.Id, source.Version),
                RokatDesktopJsonContext.Default.BotInstallationVersionFingerprint),
                source.Version);
            SetSelected(await ExecuteAsync((a, t, c) => action(a, t, source.Id, request, c), ct));
            // A successful check can leave the version unchanged. The next check must fetch a fresh result.
            _attempts.Remove(operation);
            DisplayName = nameDraft;
            CommandNamespace = namespaceDraft;
            _access.Restore(permissionDraft);
            foreach (var channel in Channels) channel.Selected = channelDraft.Contains(channel.Id);
            ApplyRoleEditor(roleDraft);
            RefreshPresentation();
        });
    }

    private bool CanPollIntent() => _visible && !IsBusy && CanManage &&
        Intent is { State: "PendingConsent" or "Connecting" };

    private async Task PollIntentAsync()
    {
        if (Intent is not { State: "PendingConsent" or "Connecting" } pending) return;
        var updated = await ExecuteAsync((a, t, c) => _api.GetBotInstallationIntentAsync(a, t, pending.Id, c),
            _lifetime.Token);
        if (Intent?.Id != pending.Id || !CanManage) return;
        Intent = updated;
        if (updated is { State: "Failed", ErrorCode: "BotApiVersionUnsupported" })
            Error = TextValue.Resource("BotErrorBotApiVersionUnsupported");
        RefreshPresentation();
        if (updated.InstallationId is not { } id) return;

        var installation = await ExecuteAsync((a, t, c) => _api.GetBotIntegrationAsync(a, t, id, c),
            _lifetime.Token);
        if (Intent?.Id != pending.Id || !CanManage) return;
        Intent = null;
        SetSelected(installation);
    }

    private void UpdatePolling()
    {
        if (_visible && CanManage && Intent is { State: "PendingConsent" or "Connecting" }) _poller.Start();
        else _poller.Stop();
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (!CanEdit) return;
        IsBusy = true;
        Error = string.Empty;
        Status = string.Empty;
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            IsBusy = false;
            if (_pendingProposalSnapshot is { } snapshot)
            {
                _pendingProposalSnapshot = null;
                ApplyProposalSnapshot(snapshot);
            }
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<Uri, string, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var result = await _client.ExecuteAsync((_, a, t, c) => action(a, t, c), ct);
        return !CanManage ? throw new OperationCanceledException(ct) : result;
    }

    private void ShowError(Exception exception)
    {
        _logger.WriteSafeFailure(exception, "bot integration administration");
        Status = string.Empty;
        Error = TextValue.Resource(exception switch
        {
            AppApiException { ServerCode: "WebhookHttpsRequired" } => "BotWebhookHttpsRequired",
            AppApiException { ServerCode: "BotPublicServerOriginRequired" } => "BotPublicServerOriginRequired",
            AppApiException { ServerCode: "BotConfigurationUrlInvalid" } => "BotErrorBotConfigurationUrlInvalid",
            AppApiException { ServerCode: "BotConfigurationInvalid" } => "BotErrorBotConfigurationInvalid",
            AppApiException { ServerCode: "BotSchemaUnsupported" } => "BotErrorBotSchemaUnsupported",
            AppApiException { ServerCode: "BotApiVersionUnsupported" } => "BotErrorBotApiVersionUnsupported",
            AppApiException { StatusCode: 409 } => "AdminConflict",
            _ => "UiActionConnectionFailed"
        });
    }

    private void NotifyProposalCount() =>
        ProposalCountChanged?.Invoke(Integrations.Count(item => item.NeedsApproval));

    private void ApplyList(IReadOnlyList<BotInstallationDto> installations, bool preserveEditor = false)
    {
        var selected = _requestedInstallation ?? SelectedIntegration?.Id;
        _requestedInstallation = null;
        _applying = true;
        try
        {
            Integrations.Clear();
            foreach (var installation in installations) Integrations.Add(new BotIntegrationItem(installation));
            if (!preserveEditor) SelectedIntegration = Integrations.FirstOrDefault(item => item.Id == selected);
        }
        finally
        {
            _applying = false;
        }

        NotifyProposalCount();
        RefreshPresentation();
    }

    private void SetSelected(BotInstallationDto installation)
    {
        var item = new BotIntegrationItem(installation);
        var old = Integrations.FirstOrDefault(row => row.Id == item.Id);
        _applying = true;
        try
        {
            if (old is not null) Integrations[Integrations.IndexOf(old)] = item;
            else Integrations.Add(item);
            SelectedIntegration = item;
        }
        finally
        {
            _applying = false;
        }

        NotifyProposalCount();
        Intent = null;
        PendingDelete = false;
        ApplyEditor();
        if (old is null && _pendingProposalSnapshot is { } queued && queued.All(bot => bot.Id != item.Id))
            _pendingProposalSnapshot = [.. queued, installation];
        if (old is null || old.Source.ProposedManifestHash != installation.ProposedManifestHash)
            InstallationsChanged?.Invoke();
    }

    private void ApplyEditor()
    {
        var manifest = Manifest;
        DisplayName = Intent?.DisplayName ?? SelectedIntegration?.DisplayName ?? manifest?.Name ?? string.Empty;
        CommandNamespace = Intent?.CommandNamespace ?? SelectedIntegration?.Source.CommandNamespace ?? string.Empty;
        if (CommandNamespace.Length == 0)
        {
            CommandNamespace = BotIntegrationPresentation.SuggestNamespace(manifest?.Name,
                Integrations.Select(item => item.Source.CommandNamespace));
        }

        _access.Apply(manifest, SelectedIntegration?.Source, _availableChannels, RefreshPresentation);

        ApplyRoleEditor(SelectedIntegration?.Source.ManageableRoleIds ?? []);
        _savedEditor = CaptureEditor();
        RefreshPresentation();
    }

    private void RefreshPresentation()
    {
        foreach (var name in new[]
                 {
                     nameof(CanManage), nameof(CanEdit), nameof(HasIntegrations), nameof(ShowNoIntegrations),
                     nameof(ShowInitialIntegrationLoadError), nameof(IsIntegrationListStale),
                     nameof(HasIntent), nameof(CanConsent),
                     nameof(CanCancelIntent), nameof(HasSelected), nameof(HasManifest),
                     nameof(HasProposal), nameof(Manifest),
                     nameof(ApplicationOrigin), nameof(ApplicationName), nameof(Developer), nameof(Description),
                     nameof(ConfigurationVersion),
                     nameof(Commands), nameof(InstalledAt), nameof(InstalledBy), nameof(LastActivity),
                     nameof(IntentDeadline), nameof(IntentState),
                     nameof(IntegrationState), nameof(IsDisabled), nameof(CanSaveProfile), nameof(CanApprove),
                     nameof(CanLoad),
                     nameof(HasNamespaceError), nameof(ProposalSummary), nameof(CanSaveWebhook), nameof(CanSaveAccess),
                     nameof(HasManageableRoles), nameof(HasCommands), nameof(HasDraftChanges), nameof(HasFeedback),
                     nameof(HasInstallationUrlError), nameof(CanChooseWebhookChannel), nameof(CanRemoveWebhookAvatar)
                 }) OnPropertyChanged(name);
        RemoveWebhookAvatarCommand.NotifyCanExecuteChanged();
        if (_writeClipboardText is not null && HasWebhookEndpoint) RefreshWebhookClipboardCommands();
        NotifyWorkspace();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetClipboardWriter(null);
        SetWebhookAvatarPicker(null);
        ClearWebhookAvatar();
        HideWebhookEndpoint();
        _poller.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
