using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Updates;
using Rokat.Client.Core.Updates;
using Rokat.Client.Transport.Http;
using Rokat.Contracts.Updates;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.PortableUpdate;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the client update schedule and presents verified release, preparation and restart states.</summary>
public sealed partial class UpdateSettingsViewModel : ObservableObject, IDisposable
{
    private readonly UpdateService _service;
    private readonly bool _supportsAutomaticUpdates;
    private readonly TimeProvider _clock;
    private readonly Func<Uri, Task> _open;
    private readonly CancellationTokenSource _lifetime = new();
    private UpdatePreferences _preferences;
    private InstalledUpdateState _installation = new(null, null);
    private CancellationTokenSource? _operation;
    private bool _started;
    private bool _waiting;
    private bool _background;
    private bool _automaticDownload;
    private string? _successfulVersion;
    private bool _exiting;
    private bool _confirmingExit;
    private bool _showActionResult;
    private StableRelease? _client;
    private readonly GitHubReleaseSource? _serverSource;

    internal UpdateSettingsViewModel(UpdateService service, Func<Uri, Task> open, TimeProvider? clock = null,
        bool? supportsAutomaticUpdates = null, GitHubReleaseSource? serverSource = null, bool restoreFailed = false)
    {
        _supportsAutomaticUpdates = supportsAutomaticUpdates ?? ClientBuild.SupportsAutomaticUpdates;
        _clock = clock ?? TimeProvider.System;
        _service = service;
        _serverSource = serverSource;
        _open = open;
        _preferences = UpdatePreferences.Load();
        ReadInstallation();
        _restoreFailed = restoreFailed;
        if (restoreFailed) RecoveryToastEventKey = new object();
        Status = restoreFailed ? RecoveryToastMessage : InitialStatus();
    }

    internal Func<bool> HasActivity { get; set; } = () => false;
    internal Func<StableRelease, Task<bool>>? ShowReleaseNotes { get; set; }
    internal Func<string, Task<bool>>? ConfirmRestart { get; set; }
    internal Func<string, Task<bool>>? ConfirmRestore { get; set; }
    internal Func<Task<bool>>? ConfirmExitForUpdate { get; set; }
    internal Action? ExitForUpdate { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestorePreviousCommand))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateAction), nameof(UpdateAction), nameof(CheckAction), nameof(ShowAboutNotes), nameof(ShowAboutActions), nameof(ShowIndeterminateProgress),
        nameof(ShowPreparedDetail), nameof(ShowRollbackDetail))]
    public partial bool IsBusy { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadProgress), nameof(ShowIndeterminateProgress))]
    public partial bool IsDownloading { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckAction), nameof(UpdateAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckOrCancelCommand), nameof(UpdateOrCancelCommand),
        nameof(RunNoticeActionCommand), nameof(CancelCommand))]
    public partial bool IsStaging { get; private set; }
    [ObservableProperty] public partial int Progress { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AboutStatus), nameof(IsUpdateAvailable), nameof(ShowManualInstallDetail),
        nameof(IsPositiveStatus), nameof(IsWarningStatus), nameof(IsErrorStatus),
        nameof(ShowDownloadProgress), nameof(ShowIndeterminateProgress), nameof(ShowSuccessfulUpdate), nameof(ShowPreparedDetail), nameof(ShowRollbackDetail))]
    public partial TextValue Status { get; private set; }
    public bool ShowManualInstallDetail => Status.ResourceKey == "UpdatesManualOnly";
    public bool IsUpdateAvailable => Status.ResourceKey == "UpdatesAvailable" || ShowManualInstallDetail;
    public TextValue AboutStatus => IsUpdateAvailable && TargetVersion is { } version
        ? TextValue.Resource("AboutUpdateAvailable", version) : Status;
    public bool IsPositiveStatus => Status?.ResourceKey is "UpdatesCurrent" or "UpdatesReady" or "UpdatesSucceeded" or "UpdatesManualRestore";
    public bool IsWarningStatus => Status?.ResourceKey is "UpdatesBusy" or "UpdatesOtherInstance" or
        "UpdatesNoStable" or "UpdatesCheckNetwork" or "UpdatesCheckTimeout" or "UpdatesCheckUnavailable" or
        "UpdatesCheckNoRelease" or "UpdatesCheckMissingKeys" or "UpdatesCheckVerificationFailed" or "UpdatesCheckFailed";
    public bool IsErrorStatus => Status?.ResourceKey is "UpdatesDownloadFailed" or "UpdatesVerificationFailed" or
        "UpdatesWriteDenied" or "UpdatesNoSpace" or "UpdatesInstallFailed" or "UpdatesAutomaticRestore" or
        "UpdatesRestoreUnavailable" or "UpdatesRestoreFailed" or "UpdatesRestoreKeptCurrent";
    public bool ShowDownloadProgress => IsDownloading && Status?.ResourceKey == "UpdatesDownloading";
    public bool ShowIndeterminateProgress => IsBusy && !ShowDownloadProgress;
    public bool ShowSuccessfulUpdate => _successfulVersion is not null && _installation.FailedVersion is null &&
        Status?.ResourceKey != "UpdatesSucceeded";
    public TextValue SuccessfulUpdateNotice => TextValue.Resource("UpdatesSucceeded", _successfulVersion ?? "");
    public bool ShowRollbackDetail => !IsBusy && RecoveryVersion is not null && Status?.ResourceKey != RecoveryNotice.ResourceKey;
    public bool ShowPreviousVersion => !_installation.IsTrialPending && _installation.PreviousVersion is not null &&
        _service.Installer.IsAvailable;
    public TextValue RestorePreviousAction => TextValue.Resource("UpdatesRestoreAction", _installation.PreviousVersion ?? "");
    private bool CanRestorePrevious => ShowPreviousVersion && !IsBusy && !_confirmingExit && !_exiting;
    public bool ShowPreparedDetail => !IsBusy && IsReady && Status?.ResourceKey != "UpdatesReady";
    public TextValue PreparedNotice => TextValue.Resource("UpdatesReady", _installation.StagedVersion ?? "");
    [ObservableProperty] public partial object? ModeSaveFailure { get; private set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Status)) RefreshNotices();
        base.OnPropertyChanged(e);
    }

    public int ModeIndex
    {
        get => (int)_preferences.Mode;
        set
        {
            if (!Enum.IsDefined((UpdateMode)value) || value == ModeIndex) return;
            var previous = _preferences.Mode;
            var next = _preferences with { Mode = (UpdateMode)value };
            if (!next.Save())
            {
                ModeSaveFailure = new object();
                OnPropertyChanged();
                return;
            }
            ModeSaveFailure = null;
            _preferences = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeHint));
            if ((_background && !UpdatePolicy.CheckAutomatically(next.Mode)) ||
                (_automaticDownload && next.Mode != UpdateMode.Automatic)) Cancel();
            if (_supportsAutomaticUpdates && _started && !IsBusy && previous != next.Mode && UpdatePolicy.CheckAutomatically(next.Mode))
                _ = RunAsync(background: true);
        }
    }

    public bool SupportsAutomaticUpdates => _supportsAutomaticUpdates;
    public TextValue ModeHint => TextValue.Resource(_supportsAutomaticUpdates
        ? $"UpdatesMode{_preferences.Mode}Hint" : "UpdatesModeLocalHint");
    public bool HasLastCheck => _preferences.CheckedAt is not null;
    public TextValue LastCheck => TextValue.Resource(!HasLastCheck ? "UpdatesUnchecked" :
        _preferences.ClientFound ? "UpdatesCheckedAt" : "UpdatesAttemptedAt");
    public TextValue? LastCheckTime => _preferences.CheckedAt is { } time
        ? TextValue.Resource("UpdatesCheckTime", time.ToLocalTime().DateTime) : null;
    public bool HasClientRelease => _client is { } release && release.ExpiresAt > _clock.GetUtcNow();
    public bool IsReady => _installation.IsReady &&
        (_client is null || !_client.IsNewerThan(_installation.StagedVersion));
    public bool CanUpdate => IsReady || AvailableClient is not null;
    public bool ShowUpdateAction => !IsBusy && CanUpdate;
    public bool ShowAboutNotes => !IsBusy && HasClientRelease && _client is { } release &&
        (release.Manifest.Version == TargetVersion || release.Manifest.Version == _successfulVersion);
    public bool ShowAboutActions => ShowUpdateAction || ShowAboutNotes;
    public TextValue UpdateAction => TextValue.Resource(IsStaging ? "UpdatesPreparingShort" : IsBusy ? "Cancel" :
        IsReady ? "UpdatesRestart" : !_service.Installer.IsAvailable ? "UpdatesManualInstall" :
        _installation.FailedVersion == TargetVersion ? "UpdatesRetry" : "UpdatesDownload");
    public TextValue CheckAction => TextValue.Resource(IsStaging ? "UpdatesPreparingShort" : IsBusy ? "Cancel" :
        _preferences.CheckedAt is not null && !_preferences.ClientFound ? "UiCheckAgain" : "UiCheckForUpdates");

    internal void Start()
    {
        if (_started) return;
        _started = true;
        _ = StartAsync(_lifetime.Token);
    }

    private async Task StartAsync(CancellationToken token)
    {
        try
        {
            // A trial's readiness file does not yet mean that its supervisor committed Current.
            var deadline = _clock.GetUtcNow() + TimeSpan.FromMinutes(3);
            while (_installation.IsTrialPending && _clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, token);
                ReadInstallation();
                if (!_installation.IsTrialPending && !IsBusy)
                {
                    Status = InitialStatus();
                    RefreshOutput();
                }
            }
            await ScheduleAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ScheduleAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(ReleaseManifestVerifier.CacheLifetime, _clock);
            do
            {
                if (_supportsAutomaticUpdates && UpdatePolicy.CheckAutomatically(_preferences.Mode)) await RunAsync(background: true, token: token);
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [RelayCommand]
    private Task CheckAsync() => RunAsync(refresh: true);

    [RelayCommand]
    private Task UpdateAsync() => UpdateAsyncCore(CancellationToken.None);

    [RelayCommand(CanExecute = nameof(CanRestorePrevious))]
    private Task RestorePreviousAsync() => CanRestorePrevious ? ConfirmAndRestartAsync(restore: true) : Task.CompletedTask;

    // Keep the initiating button available until the helper takes ownership of the package.
    private bool CanRunUpdateAction => !IsStaging;

    [RelayCommand(CanExecute = nameof(CanRunUpdateAction))]
    private void CheckOrCancel()
    {
        if (IsBusy) Cancel();
        else CheckCommand.Execute(null);
    }

    [RelayCommand(CanExecute = nameof(CanRunUpdateAction))]
    private void UpdateOrCancel()
    {
        if (IsBusy) Cancel();
        else UpdateCommand.Execute(null);
    }

    private async Task UpdateAsyncCore(CancellationToken token)
    {
        if (IsBusy || _exiting) return;
        ReadInstallation();
        if (!IsReady)
        {
            await RunAsync(refresh: true, explicitInstall: true, token: token);
            return;
        }
        await ConfirmAndRestartAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRunUpdateAction))]
    private void Cancel()
    {
        if (!IsStaging) _operation?.Cancel();
    }

    [RelayCommand]
    private Task ClientNotesAsync() => ShowNotesAsync(HasClientRelease ? _client : null);

    [RelayCommand]
    private Task ServerNotesAsync() => ShowNotesAsync(ShowServerNotice ? _server : null);

    private async Task ShowNotesAsync(StableRelease? release)
    {
        if (release is not null && ShowReleaseNotes is { } show && await show(release) &&
            !_lifetime.IsCancellationRequested)
            await _open(release.Page);
    }

    [RelayCommand]
    private Task ServerGuideAsync() =>
        ShowServerGuide ? _open(new Uri($"https://rokat.net/wiki.html?lang={Strings.Culture.TwoLetterISOLanguageName}#server-maintenance")) : Task.CompletedTask;

    private async Task RunAsync(bool background = false, bool refresh = false, bool explicitInstall = false,
        CancellationToken token = default)
    {
        if (_exiting || _confirmingExit || IsBusy || _lifetime.IsCancellationRequested) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        _operation = operation;
        _background = background;
        if (!background && _successfulVersion is not null)
        {
            _successfulVersion = null;
            OnPropertyChanged(nameof(ShowSuccessfulUpdate));
        }
        var downloading = false;
        _showActionResult = explicitInstall;
        IsBusy = true;
        Progress = 0;
        Status = TextValue.Resource("UpdatesChecking");
        try
        {
            var result = await _service.CheckAsync(refresh, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            _client = result.Release;
            WatchReleaseExpiry();
            _preferences = _preferences with
            {
                CheckedAt = _clock.GetUtcNow(),
                ClientFound = _client is not null,
                LastFailure = result.Failure
            };
            _preferences.Save();
            ReadInstallation();
            RefreshOutput();
            if (_client is null)
            {
                Status = FailedCheckStatus(result.Failure);
                return;
            }
            if (!_client.IsNewerThan(ClientBuild.Version))
            {
                Status = TextValue.Resource("UpdatesCurrent");
                return;
            }
            if (IsReady)
            {
                Status = InitialStatus();
                return;
            }
            if (!_service.Installer.IsAvailable)
            {
                Status = TextValue.Resource("UpdatesManualOnly");
                if (explicitInstall) await _open(_client.Page);
                return;
            }
            if (!explicitInstall && (!_supportsAutomaticUpdates || !UpdatePolicy.ShouldStage(_preferences.Mode, _client, _installation)))
            {
                Status = RecoveryVersion == _client.Manifest.Version
                    ? RecoveryNotice
                    : TextValue.Resource("UpdatesAvailable", _client.Manifest.Version);
                return;
            }
            _automaticDownload = !explicitInstall;
            IsDownloading = true;
            downloading = true;
            Status = TextValue.Resource("UpdatesDownloading", _client.Manifest.Version);
            var progress = new Progress<int>(value =>
            {
                if (!ReferenceEquals(_operation, operation) || !IsDownloading) return;
                Progress = value;
                if (value == 100) Status = TextValue.Resource("UpdatesVerifying");
            });
            await _service.PrepareAsync(_client, explicitInstall, progress,
                () =>
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    IsStaging = true;
                    IsDownloading = false;
                    Status = TextValue.Resource("UpdatesPreparing");
                }, DispatcherPriority.Default, operation.Token).GetTask(), operation.Token);
            ReadInstallation();
            if (IsReady && (_preferences.DismissedFailure is not null || _preferences.DismissedManualRestore is not null))
            {
                _preferences = _preferences with { DismissedFailure = null, DismissedManualRestore = null };
                _preferences.Save();
            }
            Status = IsReady ? InitialStatus() : TextValue.Resource("UpdatesInstallFailed");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            Status = TextValue.Resource(downloading ? "UpdatesCancelled" : "UpdatesCheckCancelled");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or
            InvalidOperationException or InvalidDataException or Win32Exception or OperationCanceledException)
        {
            ReportProblem(error);
        }
        finally
        {
            _background = false;
            _automaticDownload = false;
            _operation = null;
            IsStaging = false;
            IsDownloading = false;
            IsBusy = false;
            RefreshOutput();
        }
    }

    private TextValue InitialStatus()
    {
        if (_installation.IsReady) return TextValue.Resource("UpdatesReady", _installation.StagedVersion!);
        if (RecoveryVersion is not null) return RecoveryNotice;
        if (_successfulVersion is { } updated) return TextValue.Resource("UpdatesSucceeded", updated);
        return _preferences.CheckedAt is null ? TextValue.Resource("UpdatesUnchecked") :
            _preferences.ClientFound ? TextValue.Resource("UpdatesLastSuccess") : FailedCheckStatus(_preferences.LastFailure);
    }

    private static TextValue FailedCheckStatus(ReleaseCheckFailure failure) => TextValue.Resource(failure switch
    {
        ReleaseCheckFailure.Network => "UpdatesCheckNetwork",
        ReleaseCheckFailure.Timeout => "UpdatesCheckTimeout",
        ReleaseCheckFailure.ServiceUnavailable => "UpdatesCheckUnavailable",
        ReleaseCheckFailure.NoRelease => "UpdatesCheckNoRelease",
        ReleaseCheckFailure.MissingKeys => "UpdatesCheckMissingKeys",
        ReleaseCheckFailure.VerificationFailed => "UpdatesCheckVerificationFailed",
        _ => "UpdatesCheckFailed"
    });

    private void RefreshOutput()
    {
        foreach (var name in new[] { nameof(LastCheck), nameof(LastCheckTime), nameof(HasLastCheck), nameof(CheckAction),
                     nameof(ShowPreviousVersion), nameof(RestorePreviousAction),
                     nameof(HasClientRelease), nameof(CanUpdate), nameof(IsReady), nameof(UpdateAction), nameof(ShowPreparedDetail), nameof(PreparedNotice), nameof(ShowRollbackDetail), nameof(ShowSuccessfulUpdate), nameof(SuccessfulUpdateNotice), nameof(ShowAboutNotes), nameof(ShowAboutActions) })
            OnPropertyChanged(name);
        RestorePreviousCommand.NotifyCanExecuteChanged();
        RefreshNotices();
    }

    private void ReadInstallation()
    {
        var previousRecovery = (RecoveryVersion, _installation.WasManualRestore);
        try { _installation = _service.Installer.ReadStatus(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _installation = new InstalledUpdateState(null, null);
            ReportProblem(error);
        }
        if (_installation.SuccessfulUpdateId is { } id && _installation.SuccessfulVersion is { } version &&
            id != _preferences.SeenSuccessfulUpdateId && !_installation.IsTrialPending && _installation.FailedVersion is null)
        {
            _successfulVersion = version;
            _preferences = _preferences with { SeenSuccessfulUpdateId = id };
            _preferences.Save();
        }
        if (_installation.FailedVersion is not null) _successfulVersion = null;
        if (previousRecovery != (RecoveryVersion, _installation.WasManualRestore))
        {
            RecoveryToastEventKey = RecoveryVersion is null ? null : new object();
            _dismissedRecoveryToastVersion = null;
        }
    }

    private async Task ConfirmAndRestartAsync(bool restore = false)
    {
        var version = restore ? _installation.PreviousVersion : _installation.StagedVersion;
        var confirm = restore ? ConfirmRestore : ConfirmRestart;
        if (_confirmingExit || _exiting || IsBusy || version is null || confirm is null) return;
        _confirmingExit = true;
        RestorePreviousCommand.NotifyCanExecuteChanged();
        try
        {
            if (!await confirm(version) || _lifetime.IsCancellationRequested ||
                ExitForUpdate is not { } exit || ConfirmExitForUpdate is not { } confirmExit) return;
            _showActionResult = true;
            if (!CanRestart(version, restore)) return;
            // Check the copy before asking the user to discard any unsaved work.
            if (restore && (!await VerifyPreviousAsync(version) || !CanRestart(version, restore))) return;
            if (!await confirmExit() || !CanRestart(version, restore)) return;
            if (restore) _service.Installer.RestorePrevious(version);
            else _service.Installer.Apply();
            _exiting = true;
            exit();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or InvalidDataException)
        {
            if (!restore) ReportProblem(error);
            else
            {
                Log.Logger.WriteSafeFailure(error, "RestorePrevious");
                Status = TextValue.Resource(error switch
                {
                    PortableUpdateBusyException => "UpdatesOtherInstance",
                    UnauthorizedAccessException => "UpdatesWriteDenied",
                    InvalidDataException or FileNotFoundException or DirectoryNotFoundException => "UpdatesRestoreUnavailable",
                    _ => "UpdatesRestoreFailed"
                });
            }
        }
        finally
        {
            _confirmingExit = false;
            RestorePreviousCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task<bool> VerifyPreviousAsync(string version)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        var previousStatus = Status;
        IsBusy = true;
        Status = TextValue.Resource("UpdatesRestoreChecking");
        try
        {
            await _service.Installer.VerifyPreviousAsync(version, operation.Token);
            return !operation.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { return false; }
        finally
        {
            _operation = null;
            IsBusy = false;
            Status = previousStatus;
        }
    }

    // Never switch to another target, interrupt new activity or exit after the owner has closed.
    private bool CanRestart(string version, bool restore)
    {
        if (_lifetime.IsCancellationRequested || _exiting || IsBusy) return false;
        ReadInstallation();
        RefreshOutput();
        if (restore && (!ShowPreviousVersion || _installation.PreviousVersion != version))
        {
            Status = TextValue.Resource("UpdatesRestoreUnavailable");
            return false;
        }
        if (!restore && (!IsReady || _installation.StagedVersion != version)) return false;
        var active = HasActivity();
        if (!active && !_service.Installer.IsInUse) return true;
        Status = TextValue.Resource(active ? "UpdatesBusy" : "UpdatesOtherInstance");
        if (!_waiting) _ = WaitForIdleAsync(_lifetime.Token);
        return false;
    }

    private async Task WaitForIdleAsync(CancellationToken token)
    {
        _waiting = true;
        try
        {
            while (HasActivity() || _service.Installer.IsInUse)
                await Task.Delay(TimeSpan.FromSeconds(2), _clock, token);
            // An earlier click does not authorize an unexpected restart after a call.
            if (!_exiting && !IsBusy && Status.ResourceKey is "UpdatesBusy" or "UpdatesOtherInstance")
                Status = InitialStatus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _waiting = false; }
    }

    private void ReportProblem(Exception error)
    {
        _showActionResult = true;
        Log.Logger.WriteSafeFailure(error, "ClientUpdate");
        Status = TextValue.Resource(error switch
        {
            PortableUpdateBusyException => "UpdatesOtherInstance",
            UnauthorizedAccessException => "UpdatesWriteDenied",
            InvalidDataException => "UpdatesVerificationFailed",
            HttpRequestException or OperationCanceledException => "UpdatesDownloadFailed",
            IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } => "UpdatesNoSpace",
            _ => "UpdatesInstallFailed"
        });
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _expiry?.Dispose();
        _serverSelection?.Dispose();
        _serverSource?.Dispose();
        _service.Dispose();
        _lifetime.Dispose();
    }
}
