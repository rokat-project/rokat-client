using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Edits the owner's Rokat Network settings with revision-bound confirmation.</summary>
public sealed partial class NetworkSettingsViewModel(AdministrationClient client) : ObservableObject
{
    public NetworkPublicationEditorViewModel Card => field ??= new NetworkPublicationEditorViewModel(RefreshState);
    private NetworkSettingsDto? _snapshot;
    private NetworkOptionsDto? _original;
    public NetworkQuotaViewModel Quota => field ??= new NetworkQuotaViewModel(RefreshState);
    private bool _snapshotIsFresh = true;

    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsSaving { get; private set; }
    [ObservableProperty] public partial bool IsConfirmationVisible { get; private set; }
    [ObservableProperty] public partial bool IsCardDetailsVisible { get; private set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial bool Profiles { get; set; }
    [ObservableProperty] public partial bool Recommendations { get; set; }
    [ObservableProperty] public partial bool Publication { get; set; }
    [ObservableProperty] public partial bool IsQuotaEditing { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial object? ErrorEvent { get; private set; }

    partial void OnErrorChanged(string? value) => ErrorEvent = value is null ? null : new object();

    public bool CanEdit => HasSnapshot && client is { HasFullAccess: true, SupportsNetwork: true } &&
        !IsLoading && !IsSaving && !IsConfirmationVisible;
    public bool CanCommit => client is { HasFullAccess: true, SupportsNetwork: true } && !IsLoading && !IsSaving && _snapshot is not null &&
                             _snapshotIsFresh && IsValid;
    public bool CanDismissConfirmation => !IsLoading && !IsSaving;
    public bool NeedsConflictRefresh => IsConfirmationVisible && !_snapshotIsFresh;
    public bool CanRetryConflictRefresh => client is { HasFullAccess: true, SupportsNetwork: true } && NeedsConflictRefresh &&
                                           !IsLoading && !IsSaving;
    public bool HasPassword => _snapshot?.PasswordRequired == true;
    public bool HasSnapshot => _snapshot is not null;

    internal void UpdatePasswordRequired(bool required)
    {
        if (_snapshot is not { } snapshot || snapshot.PasswordRequired == required) return;
        _snapshot = snapshot with { PasswordRequired = required };
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(ShowProtectedProfileHelp));
        OnPropertyChanged(nameof(ShowCard));
        OnPropertyChanged(nameof(AddressStatus));
        OnPropertyChanged(nameof(CardStatus));
    }
    public string ServerName { get; private set; } = string.Empty;
    public string ServerDisplayName => string.IsNullOrWhiteSpace(ServerName) ? client.Address.Host : ServerName;
    public string ConfirmationTitle
    {
        get
        {
            var original = _original;
            var disableProfiles = original?.Enabled == true && IsEnabled && original.Profiles && !Profiles;
            var disableRecommendations = original?.Enabled == true && IsEnabled && original.Recommendations && !Recommendations;
            var disablePublication = original?.Enabled == true && IsEnabled && original.Publication && !Publication;
            var disabled = new[] { disableProfiles, disableRecommendations, disablePublication }.Count(value => value);
            var key = original?.Enabled == true && !IsEnabled ? "NetworkConfirmDisableAllTitle" :
                disabled > 1 ? "NetworkConfirmDisableSelectedTitle" :
                disableProfiles ? "NetworkConfirmDisableProfilesTitle" :
                disableRecommendations ? "NetworkConfirmDisableRecommendationsTitle" :
                disablePublication ? "NetworkConfirmDisablePublicationTitle" : "NetworkAdminConfirmTitle";
            return string.Format(Strings.Get(key), ServerDisplayName);
        }
    }
    public int RetentionDays => Usage?.RetentionDays ?? 30;
    public string RetentionText => string.Format(Strings.Get("NetworkAdminRetentionCurrent"), RetentionDays);
    public long NewQuotaBytes => Quota.Bytes;
    public string AddressStatus => HasPassword ? Strings.Get("NetworkAdminAddressPassword") :
        string.IsNullOrWhiteSpace(_snapshot?.PublicAddress) ? Strings.Get("NetworkAdminAddressMissing") :
        IsPublicOrigin(_snapshot?.PublicAddress)
            ? string.Format(Strings.Get("NetworkAdminAddressConfigured"), _snapshot?.PublicAddress ?? string.Empty)
            : Strings.Get("NetworkAdminAddressNotPublic");
    public string CardStatus => HasPassword ? Strings.Get("NetworkAdminAddressPassword") :
        string.IsNullOrWhiteSpace(_snapshot?.PublicAddress) ? Strings.Get("NetworkAdminAddressMissing") :
        !IsPublicOrigin(_snapshot?.PublicAddress) ? Strings.Get("NetworkAdminAddressNotPublic") :
        Card.IncompleteReason ?? Strings.Get("NetworkAdminAddressCheckPending");
    public bool ShowProtectedProfileHelp => HasPassword && IsEnabled && Profiles;
    public bool ShowCard => IsEnabled && Publication && !HasPassword;

    public long ProfileBytes => Usage?.ProfileBytes ?? 0;
    public long RecommendationBytes => Usage?.RecommendationBytes ?? 0;
    public long UsedBytes => Storage.Bytes;
    public int CopyCount => Usage?.CopyCount ?? 0;
    internal event Action<NetworkSettingsDto>? UsageRead;
    public bool CanSave => CanEdit && CanCommit && HasChanges;
    public bool IsValid => NewQuotaBytes > 0 && Card.FitsDraft;
    public bool HasChanges => _original is not null && CreateOptions() != _original;
    public double UsagePercent => NewQuotaBytes == 0 ? 0 : Math.Min(100.0, UsedBytes * 100.0 / NewQuotaBytes);
    private static string Size(long bytes) =>
        LocalizationService.Current.Render(NetworkQuotaViewModel.Format(bytes));
    public string QuotaText => string.Format(Strings.Get("NetworkAdminTotal"), Size(UsedBytes), Size(NewQuotaBytes));
    public string QuotaReductionText => string.Format(Strings.Get("NetworkAdminQuotaReduction"),
        Size(UsedBytes), Size(NewQuotaBytes));
    private bool DisablingFeature => _original?.Enabled == true && (!IsEnabled ||
        _original.Profiles && !Profiles || _original.Recommendations && !Recommendations ||
        _original.Publication && !Publication);
    public string ConfirmationButtonText => Strings.Get(DisablingFeature
        ? "NetworkAdminConfirmDisable" : NewQuotaBytes < UsedBytes && NewQuotaBytes < _original?.QuotaBytes
            ? "NetworkAdminConfirmReduction" : "NetworkAdminConfirm");
    public string ConfirmationConsequences => string.Join("\n\n", new[]
    {
        _original is { Enabled: true, Profiles: true } && (!IsEnabled || !Profiles)
            ? string.Format(Strings.Get("NetworkConfirmDisableProfiles"), CopyCount, RetentionDays) : null,
        _original is { Enabled: true, Recommendations: true } && (!IsEnabled || !Recommendations)
            ? Strings.Get("NetworkConfirmDisableRecommendations") : null,
        _original is { Enabled: true, Publication: true } && (!IsEnabled || !Publication)
            ? Strings.Get("NetworkConfirmDisablePublication") : null,
        _original is { Enabled: true } && (!IsEnabled || _original.Profiles && !Profiles)
            ? Strings.Get("NetworkConfirmProfileSideEffects") : null,
        NewQuotaBytes < (_original?.QuotaBytes ?? long.MaxValue) && NewQuotaBytes < UsedBytes ? QuotaReductionText : null
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsLoading) or nameof(IsSaving) or nameof(IsConfirmationVisible) or nameof(IsEnabled)
                or nameof(Profiles) or nameof(Recommendations) or nameof(Publication))
            RefreshState();

        base.OnPropertyChanged(e);
    }

    [RelayCommand]
    private void ToggleQuotaEditor() => IsQuotaEditing = !IsQuotaEditing;

    private void RefreshState()
    {
        foreach (var name in new[] { nameof(HasSnapshot), nameof(NeedsConflictRefresh), nameof(CanEdit),
                     nameof(CanSave), nameof(IsValid), nameof(HasChanges),
                     nameof(CanCommit), nameof(CanDismissConfirmation), nameof(CanRetryConflictRefresh), nameof(ConfirmationTitle),
                     nameof(QuotaText), nameof(UsagePercent), nameof(QuotaReductionText),
                     nameof(ConfirmationConsequences), nameof(ConfirmationButtonText), nameof(ShowProtectedProfileHelp),
                     nameof(ShowCard),
                     nameof(NewQuotaBytes), nameof(AddressStatus), nameof(CardStatus),
                     nameof(RetentionDays), nameof(RetentionText) }) OnPropertyChanged(name);
        SaveCommand.NotifyCanExecuteChanged();
        RetryConflictRefreshCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ToggleCardDetails() => IsCardDetailsVisible = !IsCardDetailsVisible;

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (!client.HasFullAccess || !client.SupportsNetwork) return;
        IsLoading = true;
        Error = null;
        try
        {
            var value = await client.ExecuteAsync((api, address, token, ct) => api.GetNetworkSettingsAsync(address, token, ct), cancellationToken);
            Apply(value);
            var info = await client.Api.GetServerInfoAsync(client.Address, cancellationToken);
            ServerName = info.Name;
            OnPropertyChanged(nameof(ServerName));
            OnPropertyChanged(nameof(ServerDisplayName));
            OnPropertyChanged(nameof(ConfirmationConsequences));
            OnPropertyChanged(nameof(ConfirmationTitle));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Error = exception is Client.Core.Transport.AppApiException { PublicExplanation: { Length: > 0 } explanation }
                ? explanation : Strings.Get("NetworkAdminLoadFailed");
        }
        finally { IsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!CanSave) return;
        if (!string.IsNullOrWhiteSpace(ConfirmationConsequences))
        {
            IsConfirmationVisible = true;
            return;
        }
        await PersistAsync(null, cancellationToken);
    }

    [RelayCommand]
    private void CancelConfirmation() { if (CanDismissConfirmation) IsConfirmationVisible = false; }

    [RelayCommand]
    internal void ResetChanges()
    {
        if (IsSaving || Usage is not { } current) return;
        IsConfirmationVisible = false;
        Error = null;
        Apply(current);
    }

    [RelayCommand(CanExecute = nameof(CanRetryConflictRefresh))]
    private async Task RetryConflictRefreshAsync(CancellationToken cancellationToken)
    {
        if (!CanRetryConflictRefresh) return;
        IsLoading = true;
        Error = null;
        try
        {
            await RefreshBaseKeepingDraftAsync(cancellationToken);
            Error = Strings.Get("NetworkAdminConflict");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _snapshotIsFresh = false;
            IsConfirmationVisible = true;
            Error = Strings.Get("NetworkAdminConflictReloadFailed");
        }
        finally
        {
            IsLoading = false;
            RefreshState();
        }
    }

    [RelayCommand]
    private async Task ConfirmSaveAsync(CancellationToken cancellationToken)
    {
        if (!CanCommit || !IsConfirmationVisible || _snapshot is null) return;
        await PersistAsync(new NetworkConfirmationDto(_snapshot.InstanceId, _snapshot.Revision,
            CreateOptions(), UsedBytes > CreateOptions().QuotaBytes), cancellationToken);
    }

    private async Task PersistAsync(NetworkConfirmationDto? confirmation, CancellationToken cancellationToken)
    {
        if (!CanCommit || _snapshot is null) return;
        IsSaving = true;
        Error = null;
        var snapshot = _snapshot;
        var proposed = CreateOptions();
        try
        {
            var request = new UpdateNetworkSettingsRequest(snapshot.InstanceId, snapshot.Revision, proposed,
                confirmation);
            var value = await client.ExecuteAsync((api, address, token, ct) => api.UpdateNetworkSettingsAsync(address, token, request, ct), cancellationToken);
            IsConfirmationVisible = false;
            var reloadCount = value.RecommendationCount is null && Usage?.RecommendationCount is not null;
            Apply(value);
            if (reloadCount) await ReadStatisticsAfterSaveAsync(value, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            switch (exception)
            {
                case Client.Core.Transport.AppApiException { StatusCode: 409 }:
                    Error = Strings.Get("NetworkAdminConflict");
                    try { await RefreshBaseKeepingDraftAsync(cancellationToken); }
                    catch (Exception refreshException) when (refreshException is not OperationCanceledException)
                    {
                        _snapshotIsFresh = false;
                        IsConfirmationVisible = true;
                        Error = Strings.Get("NetworkAdminConflictReloadFailed");
                    }
                    break;
                case Client.Core.Transport.AppApiException { Code: Client.Core.Transport.AppApiError.Unreachable or Client.Core.Transport.AppApiError.Timeout }:
                    await ReconcileUncertainSaveAsync(proposed, confirmation, cancellationToken);
                    break;
                default:
                    {
                        Error = exception is Client.Core.Transport.AppApiException { PublicExplanation: { Length: > 0 } explanation }
                            ? explanation : Strings.Get("NetworkAdminSaveFailed");
                        break;
                    }
            }
        }
        finally { IsSaving = false; }
    }

    internal NetworkOptionsDto CreateOptions() => new(IsEnabled, Profiles, Recommendations, Publication,
        NewQuotaBytes, Card.Categories.Trim(), Card.Tags.Trim(), Card.Language.Trim().ToLowerInvariant(), Card.Description.Trim());

    private static bool IsPublicOrigin(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        ServerAddressPolicy.IsValidHttpOrigin(uri);

    private async Task RefreshBaseKeepingDraftAsync(CancellationToken cancellationToken)
    {
        var current = await client.ExecuteAsync((api, address, token, ct) => api.GetNetworkSettingsAsync(address, token, ct), cancellationToken);
        _snapshot = current;
        _original = current.Options;
        _snapshotIsFresh = true;
        NotifyUsageChanged();
        OnPropertyChanged(nameof(HasPassword)); OnPropertyChanged(nameof(RetentionDays)); OnPropertyChanged(nameof(RetentionText));
        OnPropertyChanged(nameof(AddressStatus)); OnPropertyChanged(nameof(CardStatus)); OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ConfirmationConsequences));
        OnPropertyChanged(nameof(ConfirmationTitle));
        IsConfirmationVisible = true;
        RefreshState();
    }

    private async Task ReconcileUncertainSaveAsync(NetworkOptionsDto proposed, NetworkConfirmationDto? confirmation,
        CancellationToken cancellationToken)
    {
        NetworkSettingsDto latest;
        try
        {
            latest = await client.ExecuteAsync((api, address, token, ct) => api.GetNetworkSettingsAsync(address, token, ct), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Error = Strings.Get("NetworkAdminUncertainSave");
            IsConfirmationVisible = confirmation is not null;
            return;
        }
        if (latest.Options == proposed)
        {
            IsConfirmationVisible = false;
            Apply(latest);
            Error = null;
            return;
        }
        _snapshot = latest;
        _original = latest.Options;
        NotifyUsageChanged();
        OnPropertyChanged(nameof(HasChanges)); OnPropertyChanged(nameof(ConfirmationConsequences)); OnPropertyChanged(nameof(RetentionText));
        IsConfirmationVisible = confirmation is not null;
        Error = Strings.Get("NetworkAdminConflict");
    }

    private void Apply(NetworkSettingsDto value)
    {
        _snapshot = value;
        _original = value.Options;
        _snapshotIsFresh = true;
        IsEnabled = value.Options.Enabled;
        Profiles = value.Options.Profiles;
        Recommendations = value.Options.Recommendations;
        Publication = value.Options.Publication;
        Quota.Load(value.Options.QuotaBytes);
        Card.Apply(value.Options);
        IsQuotaEditing = false;
        NotifyUsageChanged();
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(HasChanges)); OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(ConfirmationConsequences));
        OnPropertyChanged(nameof(ConfirmationTitle));
        OnPropertyChanged(nameof(RetentionDays)); OnPropertyChanged(nameof(RetentionText)); OnPropertyChanged(nameof(AddressStatus)); OnPropertyChanged(nameof(CardStatus));
        RefreshState();
    }
}
