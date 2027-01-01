using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Voice;
using Rokat.Media;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns administrator actions for one participant opened from the participant context menu.</summary>
public sealed partial class AdminUserViewModel : ObservableObject, IAdministrationEditor
{
    private readonly AdministrationClient _client;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _cancellationToken;
    private readonly ModerationCommandAttempt _attempt = new();
    private readonly Func<ParticipantVoiceInfoDto, CancellationToken, Task<MediaTransportDiagnostics?>>?
        _readVoiceDiagnostics;
    private Func<string, Task>? _writeClipboardText;
    private bool _disposed;

    public AdminUserViewModel(AdministrationClient client, Guid userId, string displayName, ILogger logger,
        Func<ParticipantVoiceInfoDto, CancellationToken, Task<MediaTransportDiagnostics?>>? readVoiceDiagnostics = null)
    {
        _client = client;
        _logger = logger;
        UserId = userId;
        DisplayName = displayName;
        _readVoiceDiagnostics = readVoiceDiagnostics;
        _cancellationToken = _lifetime.Token;
    }

    public Guid UserId { get; }
    public string DisplayName { get; }
    internal UnsavedChangesPrompt UnsavedChanges { get; init; } = new();
    public TextValue? UnsavedSection => HasDraftChanges ? SectionTitle : null;
    public event EventHandler? CloseRequested;
    public ObservableCollection<UserAdminRoleChoice> Roles { get; } = [];
    public ObservableCollection<UserAdminDeviceItem> Devices { get; } = [];
    public ObservableCollection<AdministrationStorageCategory> StorageCategories { get; } = [];
    public ObservableCollection<ParticipantRestrictionItem> Restrictions { get; } = [];
    public ObservableCollection<ParticipantPublishedSourceItem> VoiceSources { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDevices), nameof(ShowEmptyDevices), nameof(ShowTechnicalInfoLoading),
        nameof(HasTechnicalVoice), nameof(HasVoiceSources), nameof(HasTechnicalRestrictions),
        nameof(HasTechnicalCategories), nameof(ShowTechnicalInfoUnavailable),
        nameof(HasTechnicalInfo), nameof(TechnicalPresence), nameof(JoinedAt), nameof(LastSeenAt),
        nameof(TechnicalClientVersion), nameof(StorageSummary), nameof(StorageCounts),
        nameof(VoiceMicrophoneState), nameof(VoiceDeafened))]
    public partial ParticipantTechnicalInfoDto? TechnicalInfo { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceQuality), nameof(VoiceQualityUpdatedAt), nameof(HasVoiceQuality))]
    public partial ParticipantConnectionQualityItem? ParticipantConnectionQuality { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanUseForms), nameof(CanClose),
        nameof(ShowTechnicalInfoUnavailable), nameof(ShowTechnicalInfoLoading))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus), nameof(StatusIsError), nameof(ShowTechnicalInfoUnavailable))]
    public partial TextValue Status { get; private set; } = TextValue.Raw("");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseForms))]
    public partial bool IsReady { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRoles), nameof(ShowBan), nameof(ShowDiagnostics), nameof(ShowKick),
        nameof(CanClose), nameof(CanUseForms), nameof(ShowTechnicalInfoUnavailable), nameof(ShowTechnicalInfoLoading),
        nameof(SectionTitle), nameof(IsActionDialog), nameof(ShowDevices), nameof(ShowEmptyDevices))]
    public partial string SelectedSection { get; set; } = "roles";

    [ObservableProperty] public partial bool BanTemporary { get; set; }
    [ObservableProperty] public partial int BanMinutes { get; set; } = 60;
    [ObservableProperty] public partial string BanReason { get; set; } = "";

    [ObservableProperty] public partial bool IsBanConfirmationVisible { get; private set; }

    [ObservableProperty] public partial bool HasRoleChanges { get; private set; }
    [ObservableProperty] public partial bool HasRoles { get; private set; }

    public bool CanEdit => !IsBusy && !_disposed;
    public bool CanClose => !_disposed && (ShowDiagnostics || !IsBusy);
    public bool CanUseForms => (ShowDiagnostics || CanEdit) && IsReady;
    public bool ShowRoles => SelectedSection == "roles";
    public bool ShowBan => SelectedSection == "ban";
    public bool ShowDiagnostics => SelectedSection == "diagnostics";
    public bool ShowDevices => ShowDiagnostics && TechnicalInfo?.Devices is not null;
    public bool ShowEmptyDevices => ShowDiagnostics && TechnicalInfo?.Devices is { Count: 0 };
    public bool HasTechnicalVoice => TechnicalInfo?.Voice is not null;
    public bool HasTechnicalRestrictions => Restrictions.Count > 0;
    public bool HasTechnicalCategories => StorageCategories.Count > 0;
    public bool HasTechnicalInfo => TechnicalInfo is not null;
    public bool HasVoiceQuality => ParticipantConnectionQuality is not null;
    public bool HasVoiceSources => VoiceSources.Count > 0;
    public bool ShowTechnicalInfoUnavailable => ShowDiagnostics && TechnicalInfo is null && !IsBusy && !HasStatus;
    public bool ShowTechnicalInfoLoading => ShowDiagnostics && IsBusy && !HasTechnicalInfo;
    public TextValue VoiceQuality => ParticipantConnectionQuality?.Quality ??
                                     TextValue.Resource("UserAdminVoiceQualityUnavailable");
    public TextValue VoiceQualityUpdatedAt => ParticipantConnectionQuality?.LastUpdatedAt ??
                                               TextValue.Resource("UserAdminVoiceQualityUnavailable");
    public TextValue TechnicalPresence => TechnicalInfo is { } info
        ? PresencePresentation.Text(info.Presence)
        : TextValue.Raw("");
    public TextValue JoinedAt => TechnicalInfo?.JoinedAt is { } joinedAt
        ? TextValue.Number(joinedAt.ToLocalTime(), "g")
        : TextValue.Resource("UiNoData");
    public TextValue LastSeenAt => TechnicalInfo?.LastSeenAt is { } lastSeenAt
        ? TextValue.Number(lastSeenAt.ToLocalTime(), "g")
        : TextValue.Resource("UiNoData");
    public TextValue StorageSummary => TechnicalInfo is { } info
        ? AdministrationViewModel.FormatBytes(info.Storage.TotalBytes)
        : TextValue.Raw("");
    public TextValue StorageCounts => TechnicalInfo is { } info
        ? TextValue.Resource("UserAdminTechnicalStorageCounts", info.Storage.FileCount, info.Storage.MessageCount)
        : TextValue.Raw("");
    public TextValue VoiceMicrophoneState => TechnicalInfo?.Voice is { } voice
        ? TextValue.Resource(VoiceMicrophonePresentation.ResourceKey(voice.MicState))
        : TextValue.Raw("");
    public TextValue VoiceDeafened => TextValue.Resource(TechnicalInfo?.Voice?.IsDeafened == true
        ? "UiDisabled"
        : "UiEnabled");
    public TextValue TechnicalClientVersion => TechnicalInfo?.ClientVersion is { Length: > 0 } version
        ? TextValue.Raw(version)
        : TextValue.Resource("UiUnknown");
    public bool ShowKick => SelectedSection == "kick";
    public bool IsActionDialog => ShowKick || ShowBan;
    public TextValue KickSummary => TextValue.Resource("UserAdminKickSummary", DisplayName);
    public bool HasStatus => !TextValue.IsEmpty(Status);
    public bool StatusIsError => Status.ResourceKey is "UserAdminTechnicalIdCopyFailed"
        or "UserAdminTechnicalRefreshFailed" or "UserAdminTechnicalLoadFailed"
        or "UserAdminConflict" or "UserAdminFailed";

    internal void SetClipboardTextWriter(Func<string, Task>? writer)
    {
        if (ReferenceEquals(_writeClipboardText, writer)) return;
        _writeClipboardText = writer;
        CopyTechnicalIdCommand.NotifyCanExecuteChanged();
    }

    private bool CanCopyTechnicalId => !_disposed && _writeClipboardText is not null;

    [RelayCommand]
    private void DismissStatus() => Status = TextValue.Raw("");

    [RelayCommand(CanExecute = nameof(CanCopyTechnicalId), AllowConcurrentExecutions = true)]
    private async Task CopyTechnicalIdAsync()
    {
        if (!CanCopyTechnicalId || _writeClipboardText is not { } writer) return;
        Status = TextValue.Raw("");
        var status = "UiCopied";
        try
        {
            await writer(UserId.ToString("D"));
        }
        catch (Exception)
        {
            status = "UserAdminTechnicalIdCopyFailed";
        }

        if (!_disposed && ReferenceEquals(_writeClipboardText, writer)) Status = TextValue.Resource(status);
    }

    public TextValue SectionTitle => TextValue.Resource(SelectedSection switch
    {
        "kick" => "UserAdminKick",
        "ban" => "UserAdminBan",
        "diagnostics" => "UserAdminTechnicalInfo",
        _ => "UserAdminRoles"
    });

    public TextValue BanConfirmationSummary => BanTemporary
        ? TextValue.Resource("UserAdminUxConfirmTemporaryBan", DisplayName, BanMinutes)
        : TextValue.Resource("UserAdminUxConfirmPermanentBan", DisplayName);

    private bool CanSaveRoles => CanUseForms && HasRoleChanges;
    private bool CanRefresh => CanEdit && !HasRoleChanges;
    private bool CanPrepareBan => CanUseForms && ModerationPolicy.IsBanDraftValid(!BanTemporary, BanMinutes, BanReason);
    private bool CanConfirmBan => CanPrepareBan && IsBanConfirmationVisible;

    internal bool HasDraftChanges =>
        HasRoleChanges || BanTemporary || BanMinutes != 60 || !string.IsNullOrWhiteSpace(BanReason);

    internal Func<bool> CaptureEditGuard()
    {
        var ban = (BanTemporary, BanMinutes, BanReason);
        var roles = Roles.Select(item => (item.Role.Id, item.Assigned)).ToArray();
        return () => ban == (BanTemporary, BanMinutes, BanReason) &&
            roles.SequenceEqual(Roles.Select(item => (item.Role.Id, item.Assigned)));
    }

    public Task InitializeAsync()
    {
        return RunAsync(async () =>
        {
            if (ShowRoles) await ReloadRolesAsync();
            else IsReady = true;
            if (ShowDiagnostics) await ReloadTechnicalInfoAsync();
        });
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync()
    {
        return InitializeAsync();
    }

    private async Task ReloadRolesAsync()
    {
        var targetTask = _client.ExecuteAsync((api, address, token, ct) =>
            api.GetAdminRoleAssignmentTargetAsync(address, token, UserId, ct), _cancellationToken);
        var rolesTask = _client.ExecuteAsync((api, address, token, ct) =>
            api.GetAdminRolesAsync(address, token, ct), _cancellationToken);
        await Task.WhenAll(targetTask, rolesTask);
        if (_disposed) return;
        var user = await targetTask;
        if (user.Id != UserId) throw new AppApiException(AppApiError.InvalidResponse);
        foreach (var role in Roles) role.PropertyChanged -= OnRolePropertyChanged;
        Roles.Clear();
        var creatorActor = _client.HasFullAccess;
        var definitions = await rolesTask;
        foreach (var role in definitions.OrderBy(value => value.Position).ThenBy(value => value.Name, StringComparer.CurrentCulture))
        {
            var canManage = AdministrationEditingPolicy.CanAssignRole(creatorActor, _client.Permissions,
                user.IsCreator, user.Permissions, role.Permissions);
            var choice = new UserAdminRoleChoice(role,
                role.Id == BuiltInRoleIds.Everyone || user.RoleIds.Contains(role.Id), canManage);
            choice.PropertyChanged += OnRolePropertyChanged;
            Roles.Add(choice);
        }

        HasRoles = Roles.Count > 0;
        HasRoleChanges = false;
        IsReady = true;
        NotifyCommands();
    }

    private async Task ReloadTechnicalInfoAsync()
    {
        var info = await _client.ExecuteAsync((api, address, token, ct) =>
            api.GetAdminParticipantTechnicalInfoAsync(address, token, UserId, ct), _cancellationToken);
        if (_disposed) return;
        if (info.UserId != UserId) throw new AppApiException(AppApiError.InvalidResponse);
        Devices.Clear();
        foreach (var device in (info.Devices ?? []).OrderByDescending(value => value.IsConnected)
                     .ThenByDescending(value => value.LastSeenAt))
            Devices.Add(new UserAdminDeviceItem(device));
        StorageCategories.Clear();
        foreach (var category in info.Storage.Categories.OrderByDescending(value => value.Bytes)
                     .ThenBy(value => value.Id, StringComparer.Ordinal))
            StorageCategories.Add(new AdministrationStorageCategory(category));
        Restrictions.Clear();
        foreach (var restriction in info.Restrictions)
            Restrictions.Add(new ParticipantRestrictionItem(restriction));
        VoiceSources.Clear();
        foreach (var source in info.Voice?.PublishedSources ?? [])
            VoiceSources.Add(new ParticipantPublishedSourceItem(source));
        ParticipantConnectionQuality = null;
        TechnicalInfo = info;
        if (info.Voice is { } voice && _readVoiceDiagnostics is not null)
        {
            MediaTransportDiagnostics? diagnostics;
            try
            {
                diagnostics = await _readVoiceDiagnostics(voice, _cancellationToken);
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                _logger.Warning("Participant voice quality lookup failed with {ErrorType}", error.GetType().Name);
                diagnostics = null;
            }
            if (_disposed) return;
            var quality = diagnostics?.ConnectionQualities?.FirstOrDefault(value =>
                string.Equals(value.ParticipantIdentity, voice.Identity, StringComparison.Ordinal));
            if (quality is { Quality: not MediaConnectionQuality.Unknown })
                ParticipantConnectionQuality = new ParticipantConnectionQualityItem(quality);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveRoles))]
    private Task SaveRolesAsync()
    {
        return RunAsync(async () =>
        {
            foreach (var role in Roles.Where(value => value.Assigned != value.Original).ToArray())
            {
                var assigned = role.Assigned;
                await _client.ExecuteAsync((api, address, token, ct) => api.SetAdminRoleAssignmentAsync(address, token,
                        new SetRoleAssignmentRequest(Guid.NewGuid(), UserId, role.Role.Id, assigned), ct),
                    _cancellationToken);
                role.SetOriginal(assigned);
            }

            await ReloadRolesAsync();
            Status = TextValue.Resource("UserAdminRolesSaved");
        });
    }

    [RelayCommand(CanExecute = nameof(CanPrepareBan))]
    private void PrepareBan()
    {
        IsBanConfirmationVisible = true;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CancelBan()
    {
        IsBanConfirmationVisible = false;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmBan))]
    private Task BanAsync()
    {
        return RunAsync(async () =>
        {
            var command = _attempt.Prepare(
                new ModerationDraft("ban", !BanTemporary, BanMinutes, Optional(BanReason) ?? string.Empty),
                DateTimeOffset.UtcNow);
            await _client.ExecuteAsync((api, address, token, ct) => api.CreateAdminBanAsync(address, token,
                    new CreateBanRequest(command.RequestId, UserId, command.BanExpiresAt,
                        Optional(command.Draft.Reason)), ct),
                _cancellationToken);
            _attempt.Confirm(command);
            IsBanConfirmationVisible = false;
            BanTemporary = false;
            BanMinutes = 60;
            BanReason = "";
            if (!_disposed) CloseRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    [RelayCommand(CanExecute = nameof(CanUseForms))]
    private Task KickAsync()
    {
        return RunAsync(async () =>
        {
            await _client.ExecuteAsync((api, address, token, ct) =>
                    api.KickAdminProfileAsync(address, token, new ProfileKickRequest(Guid.NewGuid(), UserId), ct),
                _cancellationToken);
            if (!_disposed) CloseRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    private static string? Optional(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_disposed || IsBusy) return;
        IsBusy = true;
        Status = TextValue.Raw("");
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_disposed) return;
            _logger.Warning("User administration failed with {ErrorType}", error.GetType().Name);
            if (ShowDiagnostics)
                Status = TextValue.Resource(HasTechnicalInfo
                    ? "UserAdminTechnicalRefreshFailed"
                    : "UserAdminTechnicalLoadFailed");
            else
                Status = TextValue.Resource(error is AppApiException { ServerCode: "Conflict" }
                    ? "UserAdminConflict"
                    : "UserAdminFailed");
        }
        finally
        {
            if (!_disposed) IsBusy = false;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsBusy) or nameof(IsReady) or nameof(HasRoleChanges) or nameof(IsBanConfirmationVisible):
                NotifyCommands();
                break;
            case nameof(BanTemporary) or nameof(BanMinutes) or nameof(BanReason):
                OnBanDraftChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        SaveRolesCommand.NotifyCanExecuteChanged();

        PrepareBanCommand.NotifyCanExecuteChanged();
        CancelBanCommand.NotifyCanExecuteChanged();
        BanCommand.NotifyCanExecuteChanged();
        KickCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
    }

    private void OnBanDraftChanged()
    {
        IsBanConfirmationVisible = false;
        OnPropertyChanged(nameof(BanConfirmationSummary));
        NotifyCommands();
    }

    private void OnRolePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(UserAdminRoleChoice.Assigned))
        {
            HasRoleChanges = Roles.Any(value => value.Assigned != value.Original);
            OnPropertyChanged(nameof(HasDraftChanges));
        }
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => UnsavedChanges.RequestClose(UnsavedSection, this,
        () => CloseRequested?.Invoke(this, EventArgs.Empty));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnsavedChanges.CancelFor(this);
        SetClipboardTextWriter(null);
        foreach (var role in Roles) role.PropertyChanged -= OnRolePropertyChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
