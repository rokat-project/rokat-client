using CommunityToolkit.Mvvm.Input;
using Lucide.Avalonia;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Updates;
using Rokat.Contracts.Updates;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.ViewModels.Shell;

public sealed partial class UpdateSettingsViewModel
{
    private DesktopShellPreferences? _shell;
    private ServerContext? _context;
    private CancellationTokenSource? _expiry;
    private CancellationTokenSource? _serverSelection;
    private ServerContext? _checkedServer;
    private StableRelease? _server;
    private bool _canOpenPanel;
    private string? _dismissedRecoveryToastVersion;
    private bool _restoreFailed;

    private string? RecoveryVersion => _installation.IsTrialPending ? null : _installation.FailedVersion;
    public bool IsManualRecovery => RecoveryVersion is not null && _installation.WasManualRestore == true;
    public bool IsAutomaticRecovery => RecoveryVersion is not null && _installation.WasManualRestore == false;
    public LucideIconKind RecoveryIcon => IsManualRecovery ? LucideIconKind.CircleCheck :
        IsAutomaticRecovery ? LucideIconKind.CircleExclamationPoint : LucideIconKind.RotateCcw;
    public bool ShowRecoveryNotice => RecoveryVersion is { } version &&
        version != (IsManualRecovery ? _preferences.DismissedManualRestore : _preferences.DismissedFailure);
    public bool ShowRecoveryToast => _restoreFailed || ShowRecoveryNotice && RecoveryVersion != _dismissedRecoveryToastVersion;
    public object? RecoveryToastEventKey { get; private set; }
    public bool IsRecoveryToastError => _restoreFailed || IsAutomaticRecovery;
    public bool IsRecoveryToastInformational => !_restoreFailed && _installation.WasManualRestore is null;
    public TextValue RecoveryToastMessage => _restoreFailed ? TextValue.Resource("UpdatesRestoreKeptCurrent") : RecoveryNotice;
    public TextValue RecoveryNotice => _installation.WasManualRestore switch
    {
        true => TextValue.Resource("UpdatesManualRestore", CurrentVersion),
        false => TextValue.Resource("UpdatesAutomaticRestore", RecoveryVersion ?? ""),
        _ => TextValue.Resource("UpdatesRestored", RecoveryVersion ?? "")
    };

    [RelayCommand]
    private void DismissRecoveryToast()
    {
        _restoreFailed = false;
        _dismissedRecoveryToastVersion = RecoveryVersion;
        OnPropertyChanged(nameof(ShowRecoveryToast));
    }

    [RelayCommand]
    private void HideRecovery()
    {
        if (RecoveryVersion is not { } version) return;
        _preferences = IsManualRecovery
            ? _preferences with { DismissedManualRestore = version }
            : _preferences with { DismissedFailure = version };
        _preferences.Save();
        RefreshNotices();
    }

    private void WatchReleaseExpiry()
    {
        _expiry?.Cancel();
        _expiry?.Dispose();
        _expiry = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = ExpireNoticesAsync(_expiry.Token);
    }

    private async Task ExpireNoticesAsync(CancellationToken token)
    {
        try
        {
            while (_client is not null)
            {
                var next = _client.ExpiresAt;
                var delay = next - _clock.GetUtcNow();
                if (delay > TimeSpan.Zero) await Task.Delay(delay, _clock, token);
                token.ThrowIfCancellationRequested();
                var now = _clock.GetUtcNow();
                if (_client?.ExpiresAt <= now)
                {
                    _client = null;
                    if (!IsBusy && Status.ResourceKey is "UpdatesAvailable" or "UpdatesCurrent" or "UpdatesManualOnly")
                        Status = IsReady ? InitialStatus() : TextValue.Resource("UpdatesNoStable");
                }

                RefreshOutput();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private ServerContext? ConnectedServer =>
        _context is { State: ServerContextState.Connected, SetupRequired: false } ? _context : null;

    // The local package can still be ready offline. Only fresh, verified metadata may offer a download.
    private StableRelease? AvailableClient => _client is { } release && release.ExpiresAt > _clock.GetUtcNow() &&
        release.IsNewerThan(ClientBuild.Version) ? release : null;
    public string CurrentVersion => ClientBuild.Version;
    public string? TargetVersion => IsReady ? _installation.StagedVersion : AvailableClient?.Manifest.Version;
    public string? ServerVersion => ConnectedServer?.ServerInfo?.Version;
    public bool HasServerRelease => _server is { } release && release.ExpiresAt > _clock.GetUtcNow();
    public bool ShowClientNotice => _shell is not null && TargetVersion is { } target &&
        !Dismissed(ReleaseManifestVerifier.Client, target);
    public bool ShowServerNotice => ConnectedServer is not null && ReferenceEquals(ConnectedServer, _checkedServer) && _shell is not null &&
        _server is { } release && release.ExpiresAt > _clock.GetUtcNow() && release.IsNewerThan(ServerVersion) &&
        !Dismissed(ReleaseManifestVerifier.Server, release.Manifest.Version);
    public bool ShowServerGuide => ShowServerNotice && _canOpenPanel;
    public bool HasNotices => ShowClientNotice || ShowServerNotice || ShowRecoveryNotice;
    public bool ShowBothNotices => ShowClientNotice && ShowServerNotice;
    public bool CanHideClient => ShowClientNotice;
    public bool ShowNoticeAction => IsBusy || TargetVersion is not null;
    public bool ShowNoticeNotes => !IsBusy && ShowNoticeAction && AvailableClient is { } release &&
        release.Manifest.Version == TargetVersion;
    public bool ShowVersions => !IsReady && !ShowNoticeStatus;
    private bool ShowNoticeStatus => IsBusy || _showActionResult &&
        Status.ResourceKey is not ("UpdatesReady" or "UpdatesCancelled" or "UpdatesAvailable");
    public bool ShowNoticeProgress => IsDownloading && Status.ResourceKey != "UpdatesVerifying";
    public bool ShowNoticeMessage => !ShowVersions && !ShowNoticeProgress;
    public LucideIconKind ClientIcon => IsReady ? LucideIconKind.Check : LucideIconKind.Monitor;
    public LucideIconKind ActionIcon => IsBusy ? LucideIconKind.X : IsReady ? LucideIconKind.RefreshCw :
        _service.Installer.IsAvailable ? LucideIconKind.Download : LucideIconKind.ExternalLink;
    public TextValue NoticeSummary => ShowRecoveryNotice && _installation.WasManualRestore is null ? TextValue.Resource("UpdatesHeaderRecovery") :
        ShowRecoveryNotice ? RecoveryNotice :
        ShowBothNotices ? TextValue.Resource("UpdatesHeaderBoth") :
        ShowClientNotice ? TextValue.Resource(IsReady ? "UpdatesReady" : "UpdatesAvailable", TargetVersion) :
        TextValue.Resource(ShowServerNotice ? "UpdatesHeaderServer" : "SettingsUpdates");
    public TextValue ClientNotice => ShowNoticeStatus ? Status :
        TextValue.Resource(IsReady ? "UpdatesPreparedShort" : "UpdatesAvailable", TargetVersion);
    public TextValue NoticeAction => IsBusy || IsReady || !_service.Installer.IsAvailable ? UpdateAction :
        TextValue.Resource("UpdatesDownloadVersion", TargetVersion);
    public TextValue ClientNotesTitle => TextValue.Resource("UpdatesClientNotes", _client?.Manifest.Version ?? "");

    internal void SelectServer(ServerContext? context, DesktopShellPreferences preferences, bool canOpenPanel = false)
    {
        _context = context;
        _shell = preferences;
        _canOpenPanel = canOpenPanel;
        var selected = ConnectedServer;
        if (!ReferenceEquals(selected, _checkedServer))
        {
            _serverSelection?.Cancel();
            _serverSelection?.Dispose();
            _serverSelection = null;
            _server = null;
            _checkedServer = selected;
            if (selected is not null && _serverSource is not null)
            {
                _serverSelection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _ = CheckSelectedServerAsync(selected, _serverSelection.Token);
            }
        }
        RefreshNotices();
    }

    // The official release is global, but the comparison and notice belong to the selected,
    // confirmed connection. A cancelled selection cannot publish into a later selection.
    private async Task CheckSelectedServerAsync(ServerContext selected, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && ReferenceEquals(selected, ConnectedServer))
            {
                var result = await _serverSource!.ReadCheckAsync(token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(selected, ConnectedServer)) return;
                _server = result.Release is { } release && release.ExpiresAt > _clock.GetUtcNow() ? release : null;
                RefreshNotices();
                var delay = _server is { } verified
                    ? verified.ExpiresAt - _clock.GetUtcNow()
                    : ReleaseManifestVerifier.CacheLifetime;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, _clock, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(selected, ConnectedServer)) return;
                _server = null;
                RefreshNotices();
                // On expiry, the source may revalidate the official release; no fetch on redraw
                // or role changes. On failure, retry only at the same bounded interval.
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private string DismissalKey(string product) => product != ReleaseManifestVerifier.Client && ConnectedServer is { } server
        ? $"{server.InstanceId:N}/{server.UserId:N}/{product}" : $"local/{product}";

    private bool Dismissed(string product, string version)
    {
        return _shell is not null && _shell.DismissedUpdates.TryGetValue(DismissalKey(product), out var hidden) &&
               hidden == version;
    }

    [RelayCommand]
    private void HideClient()
    {
        if (CanHideClient && TargetVersion is { } version) Hide(ReleaseManifestVerifier.Client, version);
    }

    [RelayCommand]
    private void HideServer()
    {
        if (ShowServerNotice) Hide(ReleaseManifestVerifier.Server, _server!.Manifest.Version);
    }

    private void Hide(string product, string version)
    {
        if (_shell is null) return;
        _shell.DismissedUpdates[DismissalKey(product)] = version;
        _shell.Save();
        RefreshNotices();
    }

    // The same button must remain clickable for cancellation while the download is awaiting I/O.
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanRunUpdateAction))]
    private async Task RunNoticeActionAsync()
    {
        if (IsBusy)
        {
            Cancel();
            return;
        }
        if (!ShowClientNotice || !ShowNoticeAction || _exiting) return;
        if (!IsReady)
        {
            await RunAsync(refresh: true, explicitInstall: true);
            return;
        }

        await ConfirmAndRestartAsync();
    }

    private void RefreshNotices()
    {
        foreach (var name in new[] { nameof(ShowClientNotice), nameof(ShowServerNotice), nameof(ClientNotice),
                     nameof(ClientNotesTitle), nameof(ShowUpdateAction), nameof(ShowAboutNotes), nameof(ShowAboutActions), nameof(CanHideClient), nameof(ShowServerGuide), nameof(HasServerRelease),
                     nameof(HasNotices), nameof(ShowBothNotices), nameof(NoticeSummary), nameof(ServerVersion),
                     nameof(IsManualRecovery), nameof(IsAutomaticRecovery), nameof(RecoveryIcon), nameof(IsRecoveryToastError), nameof(IsRecoveryToastInformational),
                     nameof(ShowRecoveryNotice), nameof(ShowRecoveryToast), nameof(RecoveryToastEventKey), nameof(RecoveryToastMessage), nameof(RecoveryNotice), nameof(TargetVersion),
                     nameof(ShowNoticeNotes), nameof(ShowNoticeAction), nameof(NoticeAction),
                     nameof(ShowVersions), nameof(ShowNoticeMessage), nameof(ShowNoticeProgress), nameof(ClientIcon),
                     nameof(ActionIcon) })
            OnPropertyChanged(name);
    }
}
