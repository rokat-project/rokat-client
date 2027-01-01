using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

public sealed partial class NetworkSettingsViewModel
{
    private NetworkSettingsDto? _observedUsage;
    private NetworkSettingsDto? Usage => _observedUsage ?? _snapshot;
    private NetworkStorageUsage Storage => Usage is { } usage ? NetworkStorageUsage.From(usage) : default;
    public bool IsDraftOutdated => Usage?.Revision != _snapshot?.Revision;
    public bool HasStorageWarning => Storage.Level != NetworkQuotaLevel.Normal;
    public bool IsStorageCritical => Storage.Level >= NetworkQuotaLevel.Critical;
    public string StorageWarning => Storage.Level switch
    {
        NetworkQuotaLevel.Warning => Strings.Get("NetworkUsageWarning"),
        NetworkQuotaLevel.Critical => Strings.Get("NetworkUsageCritical"),
        NetworkQuotaLevel.Full => Strings.Get("NetworkUsageFull"),
        _ => string.Empty
    };

    public string StorageSummary => string.Format(Strings.Get("NetworkAdminTotal"), Size(UsedBytes), Size(Storage.Limit));
    public string StoragePercent => string.Format(Strings.Culture, Strings.Get("UiPercentUsed"),
        decimal.Floor(Storage.Percent).ToString("N0", Strings.Culture));
    public string CommittedLimit => Size(Storage.Limit);
    public double StorageScale => Math.Max(1L, Math.Max(UsedBytes, Storage.Limit));
    public string ProfileUsageText => string.Format(Strings.Get("NetworkProfileUsage"), CopyCount);
    public string RecommendationUsageText => Usage?.RecommendationCount is { } count
        ? string.Format(Strings.Get("NetworkRecommendationUsage"), count)
        : Strings.Get("NetworkRecommendationUsageUnknown");
    public string ProfileSizeText => Size(ProfileBytes);
    public string RecommendationSizeText => Size(RecommendationBytes);
    internal async Task RefreshUsageAsync(CancellationToken cancellationToken)
    {
        if (!client.CanOpenSection("network") || IsSaving || IsLoading || IsConfirmationVisible) return;
        var current = _snapshot;
        var fresh = await client.ExecuteAsync((api, address, access, token) =>
            api.GetNetworkSettingsAsync(address, access, token), cancellationToken);
        if (!cancellationToken.IsCancellationRequested && ReferenceEquals(current, _snapshot)) UpdateUsage(fresh);
    }

    // Saving is already confirmed. An unavailable statistics read must not turn it into a failed save.
    private async Task ReadStatisticsAfterSaveAsync(NetworkSettingsDto saved, CancellationToken token)
    {
        NetworkSettingsDto fresh;
        try
        {
            fresh = await client.ExecuteAsync((api, address, access, ct) =>
                api.GetNetworkSettingsAsync(address, access, ct), token);
        }
        catch (Exception) { return; }
        if (!token.IsCancellationRequested && ReferenceEquals(saved, _snapshot) && fresh.InstanceId == saved.InstanceId &&
            fresh.Revision == saved.Revision && client.CanOpenSection("network")) NotifyUsageChanged(fresh);
    }

    /// <summary>Refreshes measurements without replacing a pending edit or changing the revision it targets.</summary>
    internal void UpdateUsage(NetworkSettingsDto value)
    {
        if (_snapshot is not { } current || !client.CanOpenSection("network") || IsSaving || IsLoading ||
            IsConfirmationVisible || current.InstanceId != value.InstanceId || value.Revision < Usage?.Revision)
            return;
        if (value.Revision != current.Revision && !HasChanges && !IsQuotaEditing && !IsCardDetailsVisible)
        {
            Apply(value);
            return;
        }
        NotifyUsageChanged(value);
    }

    private void NotifyUsageChanged(NetworkSettingsDto? observed = null)
    {
        _observedUsage = observed;
        foreach (var name in new[]
        {
            nameof(IsDraftOutdated), nameof(RetentionDays), nameof(RetentionText),
            nameof(ProfileBytes), nameof(RecommendationBytes), nameof(UsedBytes), nameof(CopyCount),
            nameof(QuotaText), nameof(UsagePercent), nameof(QuotaReductionText),
            nameof(ConfirmationConsequences), nameof(ConfirmationButtonText), nameof(ConfirmationTitle),
            nameof(StorageSummary), nameof(StoragePercent), nameof(CommittedLimit),
            nameof(StorageScale), nameof(ProfileUsageText), nameof(RecommendationUsageText),
            nameof(ProfileSizeText), nameof(RecommendationSizeText), nameof(HasStorageWarning), nameof(IsStorageCritical),
            nameof(StorageWarning)
        }) OnPropertyChanged(name);
        if (Usage is { } current) UsageRead?.Invoke(current);
    }
}
