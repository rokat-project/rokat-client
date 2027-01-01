using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Network;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Shows private recovery locations and the profile-wide Network choices.</summary>
public sealed partial class NetworkSettingsViewModel : ObservableObject, IDisposable
{
    private readonly Func<NetworkStatus> _readStatus;
    private readonly Func<NetworkAction, Guid?, string?, Task> _run;
    private readonly Func<Task<string?>> _readCode;
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private bool _disposed;
    private int _codeRevision;
    private bool _applyingStatus;
    private int _syncPreferenceVersion;
    private int _recommendationsPreferenceVersion;

    public NetworkSettingsViewModel(Func<NetworkStatus>? readStatus = null,
        Func<NetworkAction, Guid?, string?, Task>? run = null, Func<Task<string?>>? readCode = null)
    {
        _readStatus = readStatus ?? (() => DesktopNetwork.Status);
        _run = run ?? DesktopNetwork.RunAsync;
        _readCode = readCode ?? DesktopNetwork.GetCodeAsync;
        if (readStatus is null) DesktopNetwork.Changed += OnStatusChanged;
        ApplyStatus(_readStatus());
    }

    [NotifyCanExecuteChangedFor(nameof(LoadCodeCommand))]
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [NotifyPropertyChangedFor(nameof(CodeReminder))]
    [ObservableProperty] public partial bool IsCodeVisible { get; private set; }
    [ObservableProperty] public partial string Code { get; private set; } = string.Empty;
    [NotifyCanExecuteChangedFor(nameof(UnlockCopyCommand))]
    [ObservableProperty] public partial string UnlockCode { get; set; } = string.Empty;
    [ObservableProperty] public partial object? ErrorEvent { get; private set; }
    [ObservableProperty] public partial object? NoticeEvent { get; private set; }
    public string? Error
    {
        get;
        private set
        {
            SetProperty(ref field, value);
            ErrorEvent = value is null ? null : new object();
        }
    }

    public string? Notice
    {
        get;
        private set
        {
            SetProperty(ref field, value);
            NoticeEvent = value is null ? null : new object();
        }
    }

    [ObservableProperty] public partial string? PendingAction { get; private set; }
    [ObservableProperty] public partial NetworkCopyViewModel? SelectedCopy { get; private set; }
    [ObservableProperty] public partial bool SyncEnabled { get; set; } = true;
    [ObservableProperty] public partial bool RecommendationsEnabled { get; set; } = true;
    [ObservableProperty] public partial bool CanShowCode { get; private set; }
    [ObservableProperty] public partial bool IsUnavailableCodeExpanded { get; private set; }
    [ObservableProperty] public partial bool HasNoAvailableCopies { get; private set; }
    public bool CodeReminder => _readStatus().CodeReminder && !IsCodeVisible;
    public NetworkCopyViewModel? RecoveryLocation => Copies.FirstOrDefault(copy => copy.CanRecover);
    public bool HasRecoveryLocation => RecoveryLocation is not null;
    public string SyncSummary
    {
        get
        {
            var status = _readStatus();
            if (status.ResetPending) return Strings.Get("ProfileSyncPendingReset");
            if (!status.SyncEnabled) return Strings.Get("NetworkUserStatePaused");
            if (status.RequiresAttention)
                return Strings.Get("ProfileSyncCheckCopies");
            if (status.Copies.Any(c => c is { Available: true, HasCopy: true, State: NetworkCopyState.Current }))
                return Strings.Get(status.Copies.Any(c => c.State != NetworkCopyState.Current && (c.HasCopy || c.ProfilesEnabled) &&
                    c.State != NetworkCopyState.Deleted)
                    ? "ProfileSyncPartial" : "ProfileSyncCurrent");
            if (status.AvailabilityUnknown) return Strings.Get("NetworkUserAvailabilityUnknownHelp");
            if (status.Copies.Any(c => c.State == NetworkCopyState.Pending)) return Strings.Get("ProfileSyncChecking");
            return Strings.Get(status.Copies.Count == 0 ? "ProfileSyncWaiting" : "NetworkUserNoCopies");
        }
    }

    public string? LastSyncText => _readStatus().Copies.Where(c => c.HasCopy).Max(c => c.LastSuccess) is { } time
        ? string.Format(Strings.Culture, Strings.Get("NetworkSyncLastUpdated"), time.ToLocalTime().ToString("g", Strings.Culture))
        : null;

    public bool CanRequestReset => Copies.Any(copy => copy.IsResetTarget) || CanShowCode;
    public bool ShowRecoverySection => CanRequestReset || IsResetConfirmation;
    public bool CanShowUnavailableCode => !CanShowCode && CanRequestReset;
    public bool IsCopyConfirmationVisible => IsConfirmationVisible && !IsResetConfirmation;
    public bool IsPaused => !SyncEnabled;
    public string CompactSyncSummary => SyncSummary == Strings.Get("ProfileSyncCurrent") &&
        _readStatus().Copies.Where(copy => copy.HasCopy).Max(copy => copy.LastSuccess) is { } time
        ? string.Format(Strings.Culture, Strings.Get("ProfileSyncCurrentTime"), time.ToLocalTime().ToString("g", Strings.Culture))
        : SyncSummary;
    public string? CompactLastSyncText => SyncSummary == Strings.Get("ProfileSyncCurrent") ? null : LastSyncText;

    public bool IsConfirmationVisible => PendingAction is not null;
    public ObservableCollection<NetworkCopyViewModel> Copies { get; } = [];
    public int CurrentCount { get; private set; }
    public string CurrentCountText => string.Format(Strings.Get("NetworkUserCurrentCount"), CurrentCount);
    public bool IsResetPending { get; private set; }
    public bool IsWithdrawalPending { get; private set; }
    public bool CanCopyCode => IsCodeVisible && Code.Length > 0;
    public bool CanSaveCode => CanCopyCode;
    public bool IsLastConfirmedCopy => SelectedCopy is { HasCopy: true } selected &&
        !Copies.Any(copy => copy.InstanceId != selected.InstanceId && copy is { HasCopy: true, Available: true, State: NetworkCopyState.Current });
    public bool CanDeleteSelectedCopy => !IsBusy && SelectedCopy?.CanDelete == true;
    public bool CanResumeSelectedCopy => !IsBusy && SelectedCopy?.State == NetworkCopyState.Deleted;
    public bool CanRetrySelectedCopy => CanRetry();
    public string SelectedRetentionText => SelectedCopy?.RetentionText ?? string.Empty;
    public bool NeedsCode => SelectedCopy?.State == NetworkCopyState.NeedsCode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnlockButtonText))]
    public partial bool HasSyncKey { get; private set; }
    public string UnlockButtonText => Strings.Get(HasSyncKey ? "NetworkUserUnlockAndJoin" : "NetworkUserUnlock");
    public string ConfirmationText => PendingAction switch
    {
        "reset" => Strings.Get("NetworkUserResetWarning"),
        "delete" => IsLastConfirmedCopy ? Strings.Get("NetworkUserDeleteLastWarning") : Strings.Get("NetworkUserDeleteWarning"),
        "resume" => Strings.Get("NetworkUserResumeWarning"),
        _ => string.Empty
    };
    public bool IsResetConflict => SelectedCopy?.IsResetConflict == true;
    public bool IsResetConfirmation => PendingAction == "reset";
    public string ConfirmationButtonText => PendingAction switch
    {
        "reset" => Strings.Get("NetworkUserReplaceCode"),
        "delete" => Strings.Get("NetworkUserDeleteCopy"),
        "resume" => Strings.Get("NetworkUserResumeCopy"),
        _ => Strings.Get("NetworkUserConfirm")
    };

    public string ConfirmationTitle => PendingAction switch
    {
        "reset" => Strings.Get("NetworkUserResetCode"),
        "delete" => Strings.Get("NetworkUserDeleteCopy"),
        "resume" => Strings.Get("NetworkUserResumeCopy"),
        _ => Strings.Get("NetworkUserConfirmTitle")
    };

    public string CreateRecoveryFileText()
    {
        var addresses = _readStatus().Copies
            .Where(copy => copy is { State: NetworkCopyState.Current, Available: true, HasCopy: true })
            .Select(copy => copy.Address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return string.Join(Environment.NewLine, new[]
        {
            Strings.Get("NetworkUserRecoveryFileTitle"),
            string.Empty,
            Strings.Get("NetworkUserRecoveryFileCode"),
            Code,
            string.Empty,
            Strings.Get("NetworkUserRecoveryFileAddresses"),
            addresses.Length == 0 ? Strings.Get("NetworkUserRecoveryFileNoAddresses") : string.Join(Environment.NewLine, addresses),
            string.Empty,
            Strings.Get("NetworkUserRecoveryFileKeepSafe")
        });
    }

    private object? _lastCodeResult;

    public void ReportLinkCopy(bool success) => ReportCodeResult(success ? "UiLinkCopied" : "UiLinkCopyFailed", !success);
    public void ReportCodeCopied() => ReportCodeResult("NetworkUserCodeCopied", false);
    public void ReportCodeCopyFailed() => ReportCodeResult("NetworkUserCodeCopyFailed", true);
    public void ReportCodeSaved() => ReportCodeResult("NetworkUserCodeSaved", false);
    public void ReportCodeSaveFailed() => ReportCodeResult("NetworkUserCodeSaveFailed", true);

    private void ReportCodeResult(string resource, bool failed)
    {
        // A retry replaces the previous code result, but not a concurrent synchronization problem.
        if (failed)
        {
            if (ReferenceEquals(NoticeEvent, _lastCodeResult)) Notice = null;
            Error = Strings.Get(resource);
            _lastCodeResult = ErrorEvent;
        }
        else
        {
            if (ReferenceEquals(ErrorEvent, _lastCodeResult)) Error = null;
            Notice = Strings.Get(resource);
            _lastCodeResult = NoticeEvent;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PendingAction))
        {
            OnPropertyChanged(nameof(IsConfirmationVisible));
            OnPropertyChanged(nameof(ConfirmationTitle));
            OnPropertyChanged(nameof(ConfirmationText));
            OnPropertyChanged(nameof(IsResetConfirmation));
            OnPropertyChanged(nameof(ShowRecoverySection));
            OnPropertyChanged(nameof(IsCopyConfirmationVisible));
            OnPropertyChanged(nameof(ConfirmationButtonText));
        }
        base.OnPropertyChanged(e);
    }

    partial void OnSyncEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPaused));
        if (_applyingStatus) return;

        _syncPreferenceVersion++;
        _ = RunGlobalAsync(value ? NetworkAction.EnableSync : NetworkAction.DisableSync);
    }

    partial void OnRecommendationsEnabledChanged(bool value)
    {
        if (_applyingStatus) return;

        _recommendationsPreferenceVersion++;
        _ = RunGlobalAsync(value ? NetworkAction.EnableRecommendations : NetworkAction.DisableRecommendations);
    }

    private void SetSelectedCopy(NetworkCopyViewModel? copy)
    {
        foreach (var item in Copies) item.IsSelected = ReferenceEquals(item, copy);
        SelectedCopy = copy;
        UnlockCode = string.Empty;
        OnPropertyChanged(nameof(IsLastConfirmedCopy));
        OnPropertyChanged(nameof(NeedsCode));
        OnPropertyChanged(nameof(IsResetConflict));
        OnPropertyChanged(nameof(IsConfirmationVisible));
        OnPropertyChanged(nameof(CanDeleteSelectedCopy)); OnPropertyChanged(nameof(CanResumeSelectedCopy));
        OnPropertyChanged(nameof(CanRetrySelectedCopy)); OnPropertyChanged(nameof(SelectedRetentionText));
        UnlockCopyCommand.NotifyCanExecuteChanged();
        RetryCopyCommand.NotifyCanExecuteChanged();
        RequestDeleteCopyCommand.NotifyCanExecuteChanged();
        RequestResumeCopyCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ToggleUnavailableCode()
    {
        if (CanShowUnavailableCode && !IsBusy && !IsConfirmationVisible)
            IsUnavailableCodeExpanded = !IsUnavailableCodeExpanded;
    }

    [RelayCommand]
    private async Task OpenRecoveryCodeOptionsAsync()
    {
        if (IsBusy || IsConfirmationVisible) return;
        if (CanShowCode)
        {
            if (!IsCodeVisible) await LoadCodeAsync();
        }
        else if (CanShowUnavailableCode) IsUnavailableCodeExpanded = true;
    }

    [RelayCommand]
    private void RequestResetCode() => PendingAction = "reset";

    [RelayCommand]
    private void RequestDeleteCopy(NetworkCopyViewModel? copy)
    {
        if (IsBusy || IsConfirmationVisible) return;
        if (copy is not null)
        {
            if (!Copies.Contains(copy) || !copy.CanDelete) return;
            if (!ReferenceEquals(SelectedCopy, copy)) SetSelectedCopy(copy);
        }
        if (CanDeleteSelectedCopy) PendingAction = "delete";
    }

    [RelayCommand]
    private void RequestResumeCopy() => PendingAction = "resume";

    [RelayCommand]
    private void CancelConfirmation() => PendingAction = null;

    [RelayCommand]
    private async Task ConfirmActionAsync()
    {
        if (IsBusy || PendingAction is null) return;
        var action = PendingAction;
        var copyId = SelectedCopy?.InstanceId;
        PendingAction = null;
        if (action == "reset")
        {
            HideCode();
            var revision = _codeRevision;
            await ExecuteAsync(NetworkAction.ResetCode);
            if (Error is null && revision == _codeRevision) await LoadCodeAsync();
            if (Error is null && revision != _codeRevision) Notice ??= Strings.Get("NetworkCodeReady");
            return;
        }
        if (copyId is not { } id) return;
        await ExecuteAsync(action == "delete" ? NetworkAction.DeleteCopy : NetworkAction.ResumeCopy, id);
    }

    [RelayCommand(CanExecute = nameof(CanRetry))]
    private Task RetryCopyAsync() => SelectedCopy is { } copy
        ? ExecuteAsync(NetworkAction.Retry, copy.InstanceId)
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanUnlock))]
    private Task UnlockCopyAsync()
    {
        if (SelectedCopy is not { } copy || !CanUnlock()) return Task.CompletedTask;
        // The incoming copy can replace our recovery code even if a local code already exists.
        HideCode();
        return ExecuteAsync(NetworkAction.UnlockCopy, copy.InstanceId, UnlockCode.Trim());
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportZipAsync() => ExecuteAsync(NetworkAction.ExportZip);

    private bool CanLoadCode() => !_disposed && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanLoadCode))]
    private async Task LoadCodeAsync()
    {
        if (!CanLoadCode()) return;
        var revision = _codeRevision;
        try
        {
            var value = await _readCode();
            if (revision != _codeRevision) return;
            Code = value ?? string.Empty;
            IsCodeVisible = Code.Length > 0;
            Error = null;
            if (IsCodeVisible && DesktopNetwork.CodeShown is { } acknowledge) await acknowledge(Code);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (revision == _codeRevision) Error = Strings.Get("NetworkUserCodeLoadFailed");
        }
        OnPropertyChanged(nameof(CanCopyCode));
        OnPropertyChanged(nameof(CanSaveCode));
    }

    private bool CanRetry() => !IsBusy && SelectedCopy is { } copy &&
        (copy.ResetPending || copy.WithdrawalPending || copy.State is NetworkCopyState.Unknown or
            NetworkCopyState.Unavailable or NetworkCopyState.Pending or NetworkCopyState.Failed or
            NetworkCopyState.Conflict or NetworkCopyState.QuotaExceeded);
    private bool CanUnlock() => !IsBusy && NeedsCode && UnlockCode.Trim().Length > 0;
    private bool CanExport() => !IsBusy;

    [RelayCommand]
    private void SelectCopy(NetworkCopyViewModel? copy) =>
        SetSelectedCopy(ReferenceEquals(copy, SelectedCopy) ? null : copy);

    [RelayCommand]
    private void HideCode()
    {
        // Discard delayed reads from before navigation or a change of the recovery code.
        _codeRevision++;
        Code = string.Empty;
        IsCodeVisible = false;
        OnPropertyChanged(nameof(CanCopyCode));
        OnPropertyChanged(nameof(CanSaveCode));
    }

    private async Task RunGlobalAsync(NetworkAction action)
    {
        await ExecuteAsync(action);
    }

    private async Task ExecuteAsync(NetworkAction action, Guid? instanceId = null, string? code = null)
    {
        var syncVersion = _syncPreferenceVersion;
        var recommendationsVersion = _recommendationsPreferenceVersion;
        // Setting changes may arrive while another request is in flight. Queue them so a
        // quick change to the second independent preference is never silently discarded.
        await _actionGate.WaitAsync();
        IsBusy = true;
        Error = null;
        Notice = null;
        try
        {
            await _run(action, instanceId, code);
            var syncChoice = SyncEnabled;
            var recommendationsChoice = RecommendationsEnabled;
            ApplyStatus(_readStatus());
            // A response for one operation may contain a snapshot captured before another
            // local preference change. Keep that newer choice visible while its queued
            // request is being applied.
            _applyingStatus = true;
            if (_syncPreferenceVersion != syncVersion) SyncEnabled = syncChoice;
            if (_recommendationsPreferenceVersion != recommendationsVersion)
                RecommendationsEnabled = recommendationsChoice;
            _applyingStatus = false;
            if (action == NetworkAction.ResetCode && _readStatus().ResetPending)
                Notice = Strings.Get("NetworkUserResetPending");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (action is NetworkAction.ResetCode or NetworkAction.DisableSync or NetworkAction.EnableSync
                or NetworkAction.DisableRecommendations or NetworkAction.EnableRecommendations)
            {
                try { ApplyStatus(_readStatus()); }
                catch { /* Keep the pre-request status visible when even the refresh failed. */ }
            }
            Error = Strings.Get("UiActionConnectionFailed");
        }
        finally
        {
            IsBusy = false;
            _actionGate.Release();
            RefreshCommands();
        }
    }

    private void ApplyStatus(NetworkStatus status)
    {
        _applyingStatus = true;
        SyncEnabled = status.SyncEnabled;
        RecommendationsEnabled = status.Participating;
        _applyingStatus = false;
        if (CanShowCode && !status.CanShowCode) HideCode();
        if (status.CanShowCode) IsUnavailableCodeExpanded = false;
        CanShowCode = status.CanShowCode;
        HasSyncKey = status.HasSyncKey;
        HasNoAvailableCopies = status is { AvailableCount: 0, AvailabilityUnknown: false, SyncEnabled: true };
        CurrentCount = status.CurrentCount;
        OnPropertyChanged(nameof(CodeReminder));
        OnPropertyChanged(nameof(SyncSummary));
        OnPropertyChanged(nameof(LastSyncText));
        OnPropertyChanged(nameof(CompactSyncSummary));
        OnPropertyChanged(nameof(CompactLastSyncText));
        IsResetPending = status.ResetPending;
        IsWithdrawalPending = status.WithdrawalPending;
        var selectedId = SelectedCopy?.InstanceId;
        // A periodic refresh must not steal focus or reset a partially entered recovery code.
        for (var index = 0; index < status.Copies.Count; index++)
        {
            var statusCopy = status.Copies[index];
            var existing = Copies.FirstOrDefault(item => item.InstanceId == statusCopy.InstanceId);
            if (existing is null) Copies.Insert(index, new NetworkCopyViewModel(statusCopy));
            else
            {
                if (!ReferenceEquals(Copies[index], existing)) Copies.Move(Copies.IndexOf(existing), index);
                if (!existing.Matches(statusCopy)) Copies[index] = new NetworkCopyViewModel(statusCopy);
            }
        }
        while (Copies.Count > status.Copies.Count) Copies.RemoveAt(Copies.Count - 1);
        OnPropertyChanged(nameof(RecoveryLocation));
        OnPropertyChanged(nameof(HasRecoveryLocation));
        SelectedCopy = selectedId is { } id ? Copies.FirstOrDefault(copy => copy.InstanceId == id) : null;
        if (!NeedsCode) UnlockCode = string.Empty;
        if (SelectedCopy is null && PendingAction is "delete" or "resume") PendingAction = null;
        foreach (var copy in Copies) copy.IsSelected = ReferenceEquals(copy, SelectedCopy);
        OnPropertyChanged(nameof(CurrentCount));
        OnPropertyChanged(nameof(CurrentCountText));
        OnPropertyChanged(nameof(IsResetPending)); OnPropertyChanged(nameof(IsWithdrawalPending));
        if (!CanShowUnavailableCode) IsUnavailableCodeExpanded = false;
        OnPropertyChanged(nameof(CanRequestReset));
        OnPropertyChanged(nameof(ShowRecoverySection));
        OnPropertyChanged(nameof(CanShowUnavailableCode));
        OnPropertyChanged(nameof(IsLastConfirmedCopy)); OnPropertyChanged(nameof(NeedsCode));
        OnPropertyChanged(nameof(IsResetConflict));
        OnPropertyChanged(nameof(CanDeleteSelectedCopy)); OnPropertyChanged(nameof(CanResumeSelectedCopy));
        OnPropertyChanged(nameof(CanRetrySelectedCopy)); OnPropertyChanged(nameof(SelectedRetentionText));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        RetryCopyCommand.NotifyCanExecuteChanged();
        UnlockCopyCommand.NotifyCanExecuteChanged();
        ExportZipCommand.NotifyCanExecuteChanged();
        RequestDeleteCopyCommand.NotifyCanExecuteChanged();
        RequestResumeCopyCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanDeleteSelectedCopy)); OnPropertyChanged(nameof(CanResumeSelectedCopy));
        OnPropertyChanged(nameof(CanRetrySelectedCopy));
    }

    private void OnStatusChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyStatus(_readStatus());
        else Dispatcher.UIThread.Post(() => ApplyStatus(_readStatus()));
    }

    internal void ClearSensitiveInput()
    {
        // Keep in-flight operations and their results, but never reveal a code after navigation.
        HideCode();
        IsUnavailableCodeExpanded = false;
        PendingAction = null;
        SetSelectedCopy(null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DesktopNetwork.Changed -= OnStatusChanged;
        ClearSensitiveInput();
    }
}

/// <summary>Formats one recovery location without exposing credentials.</summary>
public sealed partial class NetworkCopyViewModel(NetworkCopyStatus status) : ObservableObject
{
    [ObservableProperty] public partial bool IsSelected { get; set; }
    internal bool Matches(NetworkCopyStatus other) => status == other;
    public Guid InstanceId => status.InstanceId;
    public string Name => status.Name;
    public Uri Address => status.Address;
    public TextValue TransportLabel => Servers.ServerDetailsViewModel.GetTransportLabel(Address);
    public NetworkCopyState State => status.State;
    public DateTimeOffset? LastSuccess => status.LastSuccess;
    public int RetentionDays => status.RetentionDays;
    public string RetentionText => string.Format(Strings.Culture, Strings.Get("NetworkUserRetention"), RetentionDays);
    public bool ResetPending => status.ResetPending;
    public bool IsResetConflict => status is { State: NetworkCopyState.Conflict, ResetPending: true };
    public bool IsResetTarget => status.ResetPending ||
        status.State != NetworkCopyState.Deleted && (status.ProfilesEnabled || status.HasCopy);
    public bool WithdrawalPending => status.WithdrawalPending;
    public bool HasCopy => status.HasCopy;
    /// <summary>Indicates whether this copy can be submitted for deletion.</summary>
    public bool CanDelete => status is { HasCopy: true, State: not NetworkCopyState.Deleted and not NetworkCopyState.Unknown };
    public bool Available => status.Available;
    public bool CanRecover => status is { HasCopy: true, Available: true, State: NetworkCopyState.Current };
    public bool ContributionFailed => status.ContributionFailed;
    public string StateText => Strings.Get("NetworkUserState" + State);
    public string LastSuccessText => LastSuccess?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? Strings.Get("NetworkUserNeverSynced");
}
