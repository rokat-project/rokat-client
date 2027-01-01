using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Shell;

internal enum ServerTrustReviewOutcome { Unavailable, Declined, Replaced, Failed }

/// <summary>Restores saved servers and coordinates connection requests.</summary>
public sealed partial class MainWindowViewModel
{
    private enum DesktopConnectionStage
    {
        Checking,
        Preview,
        PasswordRequired,
        Connected,
        Error
    }

    private sealed record DesktopConnectionState(
        DesktopConnectionStage Stage,
        string? ErrorCode = null,
        ServerContext? Context = null);

    [ObservableProperty] public partial ConnectionFormViewModel? ConnectionForm { get; set; }
    private ServerContextKey? _pendingSelectedServer;
    private sealed record PasswordPromptAuthority(
        ConnectionLink Link, ServerContextKey? SelectedServer, SetupConnectionStage SetupStage,
        ServerRouteFence? Fence, ServerInfoResponse? Reviewed, (Guid InstanceId, string IdentityKey)? ExpectedIdentity);
    private PasswordPromptAuthority? _passwordPromptAuthority;
    private Func<ServerTrustChange, CancellationToken, Task<bool>>? _confirmServerTrustChange;

    internal void SetServerTrustChangeConfirmation(Func<ServerTrustChange, CancellationToken, Task<bool>>? confirm) =>
        _confirmServerTrustChange = confirm;

    private async Task<ServerTrustReviewOutcome> ReviewServerTrustChangeAsync(ServerTrustChange observed,
        CancellationToken token)
    {
        if (_connections is null || _contextManager is null || _confirmServerTrustChange is not { } confirm)
            return ServerTrustReviewOutcome.Unavailable;
        try
        {
            var review = await _connections.PrepareServerTrustChangeAsync(observed, token).ConfigureAwait(true);
            if (review is null) return ServerTrustReviewOutcome.Unavailable;
            if (!await confirm(review, token).ConfigureAwait(true) || !review.CanReplace ||
                !ReferenceEquals(confirm, _confirmServerTrustChange))
                return ServerTrustReviewOutcome.Declined;
            token.ThrowIfCancellationRequested();

            // Stop stale anonymous previews at this origin before it is allowed to resolve
            // to the accepted peer. Unrelated server information stays intact.
            if (ServerDetails.Address == review.Previous.Address) ServerDetails.Clear();
            if (_serverInformationDetails?.Address == review.Previous.Address) _serverInformationDetails.Clear();

            // Retire only the previous entry at the reviewed address and await its existing shell
            // transport teardown before offering the fresh ordinary connection form.
            var entry = Contexts.FirstOrDefault(item => item.InstanceId == review.Previous.InstanceId &&
                item.ServerAddress == review.Previous.Address &&
                item.Context.ServerIdentityKey == review.Previous.IdentityKey);
            if (entry is not null) _explicitContextRemoval = (entry, null);
            try
            {
                await _contextManager.ConfirmServerTrustChangeAsync(review, token).ConfigureAwait(true);
                if (_explicitContextRemoval is { Teardown: { } teardown } removal &&
                    ReferenceEquals(removal.Entry, entry))
                    await teardown.ConfigureAwait(true);
            }
            finally
            {
                if (_explicitContextRemoval is { } removal && ReferenceEquals(removal.Entry, entry))
                    _explicitContextRemoval = null;
            }

            if (ServerDetails.Address == review.Previous.Address) ServerDetails.Clear();
            ForgetServerFiles(review.Previous, review.PreviousUserId);
            QueueNetworkChange();
            ClearReplacedPasswordAuthority(review.Previous.Address);
            return ServerTrustReviewOutcome.Replaced;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return ServerTrustReviewOutcome.Declined;
        }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "ServerTrustChange", LogEventLevel.Warning);
            return ServerTrustReviewOutcome.Failed;
        }
    }

    // The direct connection attempt already owns this gate. The ordinary AddServer form does not.
    private async Task<ServerTrustReviewOutcome> ReviewAddServerTrustChangeAsync(ServerTrustChange observed,
        CancellationToken token)
    {
        try
        {
            await _connectionOperationGate.WaitAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return ServerTrustReviewOutcome.Declined;
        }
        try
        {
            return await ReviewServerTrustChangeAsync(observed, token).ConfigureAwait(true);
        }
        finally
        {
            _connectionOperationGate.Release();
        }
    }

    internal Func<Uri?, Task>? DiagnosticExportPresenter { get; set; }

    public bool HasVisibleConnectionError =>
        _visibleConnectionErrorKey is not null || ActiveContext?.State == ServerContextState.Failed;

    [RelayCommand]
    private Task OpenConnectionDiagnosticExportAsync() =>
        DiagnosticExportPresenter?.Invoke(_visibleConnectionErrorKey switch
        {
            "InvalidLink" => null,
            not null => _pendingLink?.ServerAddress,
            _ => ActiveContext?.ServerAddress
        }) ?? Task.CompletedTask;

    [RelayCommand]
    private Task OpenSettingsDiagnosticExportAsync() =>
        DiagnosticExportPresenter?.Invoke(ActiveContext?.ServerAddress ?? ClientOperationalDiagnostics.LastServerOrigin)
        ?? Task.CompletedTask;

    private Task PresentDiagnosticExportAsync(Uri? serverAddress) =>
        DiagnosticExportPresenter?.Invoke(serverAddress) ?? Task.CompletedTask;

    /// <summary>Restores persisted user sessions independently so one unavailable server cannot block the desktop shell.</summary>
    public async Task RestoreSavedContextsAsync()
    {
        if (_contextManager is null) return;
        try
        {
            await _connectionOperationGate.WaitAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var previous = ActiveContext;
        ServerContextEntry? connected = null;
        var lastInstanceId = ShellPreferences.LastServerInstanceId;
        var lastAddress = ShellPreferences.LastServerAddress;
        try
        {
            var activeAddress = _pendingLink?.ServerAddress;
            _restoringSavedContexts = true;
            var autoConnectLast = ShellPreferences.AutoConnectLastServer;
            var connectedCount = 0;
            var passwordRequired = 0;
            var failed = 0;
            await _contextManager.RestoreSavedAsync(async result =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (activeAddress is not null && ServerContext.NormalizeAddress(result.Context.ServerAddress) ==
                        ServerContext.NormalizeAddress(activeAddress)) return;

                    switch (result.State)
                    {
                        case ServerContextState.Connected:
                            connected = result;
                            await StartContextSessionAsync(result.Context).ConfigureAwait(true);
                            await StartChatAsync(result.Context, false, cancellation.Token)
                                .ConfigureAwait(true);
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (ReferenceEquals(result, _contextManager.ActiveContext))
                                SelectContext(result, explicitSelection: false);
                            connectedCount++;
                            break;
                        case ServerContextState.PasswordRequired:
                            passwordRequired++;
                            break;
                        case ServerContextState.Failed:
                            if (result is { IsEnabled: true, ErrorCode: "Unreachable" or "Timeout" or "RequestFailed" or ApiErrorCodes.RateLimited })
                                await StartContextSessionAsync(result.Context).ConfigureAwait(true);
                            failed++;
                            break;
                        case ServerContextState.New:
                        case ServerContextState.Checking:
                        case ServerContextState.Disconnected:
                        default:
                            // Only completed connection attempts contribute to the restore summary.
                            return;
                    }
                }, stored => stored.AutoConnect && (stored.Session is null ||
                             autoConnectLast && stored.InstanceId == lastInstanceId &&
                             stored.ServerAddress.AbsoluteUri == lastAddress), cancellation.Token,
                () =>
                {
                    // Expose cancellation after the reconciled local list is selectable.
                    if (autoConnectLast && lastInstanceId.HasValue && lastAddress is not null)
                        BeginServerConnection(cancellation);
                }).ConfigureAwait(true);
            cancellation.Token.ThrowIfCancellationRequested();

            // The saved list becomes interactive before reconciliation and connection attempts finish.
            if (_selectionDuringRestore is null || !Contexts.Contains(_selectionDuringRestore))
            {
                var last = Contexts.FirstOrDefault(entry => entry.InstanceId == lastInstanceId &&
                                                            entry.ServerAddress.AbsoluteUri == lastAddress);
                SelectContext(last ?? _contextManager.ActiveContext, explicitSelection: false);
            }
            NotifyContextSelection();

            _logger.Information(
                "Saved server contexts restored. Connected={Connected} PasswordRequired={PasswordRequired} Failed={Failed}",
                connectedCount, passwordRequired, failed);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                var target = connected ?? Contexts.FirstOrDefault(entry => entry.InstanceId == lastInstanceId &&
                                                                           entry.ServerAddress.AbsoluteUri ==
                                                                           lastAddress);
                await HandleConnectionCancellationAsync(target, previous).ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (IsCredentialFailure(exception))
        {
            _logger.WriteSafeFailure(exception, "SavedCredentialsRestore", LogEventLevel.Error);
            SetConnectionError("LocalCredentials", mutateState: false);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SavedServerRestore", LogEventLevel.Error);
            SetConnectionError("RequestFailed", mutateState: false);
        }
        finally
        {
            EndServerConnection();
            _restoringSavedContexts = false;
            _selectionDuringRestore = null;
            _newsController.Start(ShowNewsWorkspace);
            _connectionOperationGate.Release();
        }
    }

    public Task ActivateAsync(string? value) => ActivateCoreAsync(value, null);

    public void SetClipboardTextProvider(Func<Task<string?>>? provider)
    {
        _clipboardTextProvider = provider;
        AddServerForm?.SetClipboardTextProvider(provider);
    }

    [Client.Core.ClientOperation("session.connect")]
    private Task ActivateCoreAsync(string? value, NewsNavigation? newsNavigation, ServerInfoResponse? reviewed = null,
        ServerContextKey? selectedServer = null)
    {
        var fence = _activation.TryParse(value, out var link) && link is not null
            ? _connections?.CaptureConnectionFence(link.ServerAddress) : null;
        _connectionAttemptCancellation?.Cancel();
        return RunConnectionAttemptAsync(value, newsNavigation, reviewed, password: null, selectedServer,
            connectionFence: fence);
    }

    private bool IsCurrentPasswordAuthority(PasswordPromptAuthority authority) =>
        ReferenceEquals(_passwordPromptAuthority, authority) && ShowPasswordPrompt &&
        ReferenceEquals(_pendingLink, authority.Link) && _pendingSelectedServer == authority.SelectedServer &&
        _setupConnectionStage == authority.SetupStage &&
        (authority.Reviewed is not null || authority.ExpectedIdentity is not null);

    private Task ConnectWithPasswordAsync(PasswordPromptAuthority authority, string password)
    {
        if (string.IsNullOrWhiteSpace(password) || !IsCurrentPasswordAuthority(authority)) return Task.CompletedTask;
        return RunConnectionAttemptAsync(null, null, authority.Reviewed, password, authority.SelectedServer,
            authority.Fence, authority);
    }

    private async Task RunConnectionAttemptAsync(string? value, NewsNavigation? newsNavigation,
        ServerInfoResponse? reviewed, string? password, ServerContextKey? selectedServer = null,
        ServerRouteFence? connectionFence = null, PasswordPromptAuthority? passwordAuthority = null)
    {
        try
        {
            await _connectionOperationGate.WaitAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }

        // A delayed callback cannot acquire authority anew after another form or trust review.
        if (password is not null && (passwordAuthority is null || !IsCurrentPasswordAuthority(passwordAuthority)))
        {
            _connectionOperationGate.Release();
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var previous = ActiveContext;
        ServerContextEntry? connected = null;
        ServerInfoResponse? info = null;
        var submittingPassword = password is not null;
        var updatedLiveConnection = false;
        var accepted = false;
        try
        {
            // A queued activation may have waited while the user opened another editor.
            if (!_restoringSavedContexts && (submittingPassword || _activation.TryParse(value, out _)) &&
                !await TryLeaveWorkspaceAsync(() => passwordAuthority is null || IsCurrentPasswordAuthority(passwordAuthority))) return;
            accepted = true;
            ConnectionLink? link;
            var wasSetupPassword = false;
            if (submittingPassword)
            {
                // Authority was captured when this exact prompt became visible, not when
                // the user eventually submitted its password.
                link = passwordAuthority!.Link;
                wasSetupPassword = passwordAuthority.SetupStage == SetupConnectionStage.PasswordRequired;
                ShowPasswordPrompt = false;
                IsServerPanelOpen = false;
                IsBusy = true;
                BeginServerConnection(cancellation);
            }
            else
            {
                _pendingSelectedServer = selectedServer;
                _pendingNewsNavigation = newsNavigation;
                if (!_activation.TryParse(value, out link) || link is null)
                {
                    SetConnectionError("InvalidLink", mutateState: false);
                    return;
                }
                BeginLinkActivation(value, link, cancellation);
            }

            if (_contextManager is null)
            {
                SetConnectionError("ConnectionUnavailable");
                return;
            }

            ConnectionCoordinator.RequireConnectionFence(connectionFence);
            if (!submittingPassword) ClientOperationalDiagnostics.SetLastServerOrigin(link.ServerAddress);
            info = await _diagnostics.CheckAsync(link.ServerAddress.AbsoluteUri, cancellation.Token).ConfigureAwait(true);
            ConnectionCoordinator.RequireConnectionFence(connectionFence);
            if (submittingPassword)
            {
                if (passwordAuthority!.ExpectedIdentity is { } expected &&
                    (info.InstanceId != expected.InstanceId || info.IdentityKey != expected.IdentityKey))
                    throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
                // Never substitute information obtained while the original prompt was open.
                reviewed = passwordAuthority.Reviewed;
                newsNavigation = _pendingNewsNavigation;
            }

            var decision = ConnectionReview.Evaluate(link.ServerAddress, info, reviewed, Contexts,
                newsNavigation?.Source.InstanceId, selectedServer);
            if (decision is ConnectionReviewResult.DifferentServer or ConnectionReviewResult.DifferentNewsSource)
            {
                if (decision == ConnectionReviewResult.DifferentServer)
                {
                    ServerDetails.Clear();
                    throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
                }
                throw new AppApiException(AppApiError.RequestFailed, "InvalidInstance");
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (!submittingPassword || decision == ConnectionReviewResult.Preview)
                _ = ServerDetails.LoadAsync(link.ServerAddress, info);
            if (decision == ConnectionReviewResult.Preview)
            {
                if (submittingPassword)
                {
                    SetSetupConnectionStage(SetupConnectionStage.None);
                }
                IsServerPanelOpen = true;
                ShowPasswordPrompt = info.PasswordRequired;
                // A refreshed review of this same server may need another confirmation.
                // Keep the submitted login password in this open operation only.
                if (submittingPassword && !wasSetupPassword && info.PasswordRequired &&
                    !info.SetupRequired && ConnectionForm is { } form)
                    form.Password = password!;
                _activeState = new DesktopConnectionState(info.PasswordRequired
                    ? DesktopConnectionStage.PasswordRequired : DesktopConnectionStage.Preview);
                SetConnectionStatus(info.PasswordRequired ? "ServerState_PasswordRequired" : "ServerNetworkReady");
                return;
            }

            if (submittingPassword)
            {
                var needsSetupPassword = info is { SetupRequired: true, PasswordRequired: true };
                SetSetupConnectionStage(needsSetupPassword ? SetupConnectionStage.PasswordRequired : SetupConnectionStage.None);
                // A credential supplied for initial setup must never be reused as a normal password or vice versa.
                if (wasSetupPassword != needsSetupPassword)
                {
                    password = null;
                }
            }

            var liveConnections = Contexts.Where(entry => entry.IsConnected).ToArray();
            var connectedEntry = await _contextManager.ConnectAsync(link, password, _localProfile.DisplayName, info,
                activate: newsNavigation is null, cancellation.Token).ConfigureAwait(true);
            connected = connectedEntry;
            updatedLiveConnection = liveConnections.Any(entry => ReferenceEquals(entry, connectedEntry));
            if (newsNavigation is not null)
            {
                _pendingNewsNavigation = null;
                var opened = await OpenConnectedNewsAsync(connectedEntry.Context, newsNavigation, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!opened && ReferenceEquals(previous, ActiveContext)) SelectContext(previous);
            }
            else
                await CompleteConnectionAsync(connectedEntry.Context, cancellation.Token).ConfigureAwait(true);
        }
        catch (AppApiException exception) when (!submittingPassword && exception.ServerCode == ApiErrorCodes.ServerPasswordRequired)
        {
            if (_pendingLink is null)
            {
                SetConnectionError("InvalidLink", mutateState: false);
                return;
            }

            _activeState = new DesktopConnectionState(DesktopConnectionStage.PasswordRequired);
            _visibleConnectionErrorKey = null;
            if (info?.SetupRequired == true) SetSetupConnectionStage(SetupConnectionStage.PasswordRequired);
            RefreshConnectionErrorAvailability();
            ShowPasswordPrompt = true;
            SetConnectionStatus("ServerState_PasswordRequired");
        }
        catch (AppApiException exception) when (exception.ServerCode == "ServerIdentityMismatch")
        {
            // A mismatch must never turn an old password, stale link, news route or rejected
            // address-move preview into TOFU. Only a fresh manual connection may review proof.
            var rejected = _pendingLink;
            var selected = _pendingSelectedServer;
            var mayReview = !submittingPassword && newsNavigation is null && reviewed is null &&
                exception.TrustChange is { } observed && rejected is not null &&
                ServerContext.NormalizeAddress(rejected.ServerAddress) == observed.Previous.Address &&
                (selected is { } old
                    ? old.InstanceId == observed.Previous.InstanceId && old.ServerAddress == observed.Previous.Address
                    : rejected.ReferenceCode is null);
            _pendingLink = null;
            _pendingSelectedServer = null;
            ShowPasswordPrompt = false;
            ServerDetails.Clear();
            OnPropertyChanged(nameof(ShowPendingServerConnection));
            ContinueServerConnectionCommand.NotifyCanExecuteChanged();
            var outcome = mayReview
                ? await ReviewServerTrustChangeAsync(exception.TrustChange!, cancellation.Token).ConfigureAwait(true)
                : ServerTrustReviewOutcome.Unavailable;
            // Removing the old context can select another server. Never allow retry of the
            // rejected route or password from before the explicit review.
            _pendingLink = null;
            _pendingSelectedServer = null;
            OnPropertyChanged(nameof(ShowPendingServerConnection));
            ContinueServerConnectionCommand.NotifyCanExecuteChanged();
            if (outcome is ServerTrustReviewOutcome.Replaced or ServerTrustReviewOutcome.Declined)
            {
                _visibleConnectionErrorKey = null;
                RefreshConnectionErrorAvailability();
                SetSetupConnectionStage(SetupConnectionStage.None);
                if (ActiveContext is not { IsConnected: true } current)
                {
                    _activeState = null;
                    SetConnectionStatus(() => TextValue.Raw(string.Empty));
                }
                else
                {
                    _activeState = new DesktopConnectionState(DesktopConnectionStage.Connected, Context: current.Context);
                    SetConnectionStatus(() => TextValue.Format(TextValue.Resource("ConnectionConnected"), current.ServerName));
                }
                // The modal is sufficient feedback. A replacement opens the regular form but
                // does not start diagnostics, sign-in or automatic reuse of any credentials.
                if (outcome == ServerTrustReviewOutcome.Replaced && !cancellation.IsCancellationRequested)
                {
                    OpenAddServer();
                    AddServerForm!.Link = exception.TrustChange!.Candidate.Address.AbsoluteUri;
                }
            }
            else
                SetConnectionError(outcome == ServerTrustReviewOutcome.Failed
                    ? "ServerTrustChangeFailed" : "ServerIdentityMismatch");
        }
        catch (AppApiException exception) when (exception.ServerCode == ServerSetupRequiredCode)
        {
            SetWaitingForServerSetup();
        }
        catch (AppApiException exception)
        {
            var retryPassword = submittingPassword && exception.ServerCode is
                ApiErrorCodes.ServerPasswordRequired or ApiErrorCodes.InvalidServerPassword;
            SetConnectionError(GetErrorKey(exception), retryPassword);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_lifetime.IsCancellationRequested)
                await HandleConnectionCancellationAsync(connected, previous, updatedLiveConnection).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            SetConnectionError("Timeout", submittingPassword);
        }
        catch (Exception exception) when (IsCredentialFailure(exception))
        {
            if (!submittingPassword) _logger.WriteSafeFailure(exception, "ConnectionCredentials", LogEventLevel.Error);
            SetConnectionError("LocalCredentials", submittingPassword);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, submittingPassword ? "PasswordConnection" : "ConnectionActivation",
                LogEventLevel.Error);
            SetConnectionError("RequestFailed", submittingPassword);
        }
        finally
        {
            if (accepted) FinishConnectionAttempt();
            else _connectionOperationGate.Release();
        }
    }

    private static bool IsCredentialFailure(Exception error) =>
        error is InvalidDataException or CryptographicException or UnauthorizedAccessException or IOException;

    private void BeginLinkActivation(string? value, ConnectionLink link, CancellationTokenSource cancellation)
    {
        ConnectionLinkText = value?.Trim() ?? string.Empty;
        IsBusy = true;
        BeginServerConnection(cancellation);
        _pendingLink = link;
        OnPropertyChanged(nameof(ShowPendingServerConnection));
        OnPropertyChanged(nameof(SetupConnectionAddress));
        RefreshServerPanelTarget();
        IsViewingServerInformation = false;
        IsAddingServer = false;
        IsServerPanelOpen = false;
        _visibleConnectionErrorKey = null;
        RefreshConnectionErrorAvailability();
        ShowPasswordPrompt = false;
        SetSetupConnectionStage(SetupConnectionStage.None);
        _activeState = new DesktopConnectionState(DesktopConnectionStage.Checking);
        SetConnectionStatus("ServerState_Checking");
    }

    private void FinishConnectionAttempt()
    {
        EndServerConnection();
        if (!ShowPasswordPrompt && _activeState?.Stage != DesktopConnectionStage.Preview) _pendingNewsNavigation = null;
        if (ShowPasswordPrompt || ShowSetupConnection || _visibleConnectionErrorKey is not null)
            IsServerPanelOpen = true;
        IsBusy = false;
        ConnectionForm?.RefreshAvailability();
        _connectionOperationGate.Release();
    }

    private async Task CompleteConnectionAsync(ServerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _activeState = new DesktopConnectionState(DesktopConnectionStage.Connected, Context: context);
        SetSetupConnectionStage(SetupConnectionStage.None);
        _visibleConnectionErrorKey = null;
        RefreshConnectionErrorAvailability();
        SetConnectionStatus(() => TextValue.Format(TextValue.Resource("ConnectionConnected"), context.ServerName));
        await StartContextSessionAsync(context).ConfigureAwait(true);
        await StartChatAsync(context, sessionToken: cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        RememberLastServer(context);
        IsNewsOpen = false;
        NotifyContextSelection();
    }

    private bool CanConnectWithPassword(PasswordPromptAuthority authority, string password) =>
        !IsBusy && IsCurrentPasswordAuthority(authority) && !string.IsNullOrWhiteSpace(password);

    partial void OnShowPasswordPromptChanged(bool value)
    {
        if (value)
        {
            if (_pendingLink is not { } pending) return;
            var reviewed = ServerDetails.Address == pending.ServerAddress ? ServerDetails.VerifiedInfo : null;
            var saved = Contexts.FirstOrDefault(item =>
                _pendingSelectedServer is { } selected ? item.Key == selected : item.ServerAddress == pending.ServerAddress);
            (Guid InstanceId, string IdentityKey)? expected = saved?.Context.ServerIdentityKey is { Length: > 0 } key
                ? (saved.InstanceId, key) : null;
            var authority = new PasswordPromptAuthority(pending, _pendingSelectedServer, _setupConnectionStage,
                _connections?.CaptureConnectionFence(pending.ServerAddress), reviewed, expected);
            _passwordPromptAuthority = authority;
            ConnectionForm = new ConnectionFormViewModel(string.Empty,
                password => CanConnectWithPassword(authority, password),
                password => ConnectWithPasswordAsync(authority, password), ShowSetupPassword);
            IsAddingServer = false;
            return;
        }

        _passwordPromptAuthority = null;
        ConnectionForm?.Dispose();
        ConnectionForm = null;
    }

    private void ClearReplacedPasswordAuthority(Uri address)
    {
        if (_pendingLink?.ServerAddress != address && _passwordPromptAuthority?.Link.ServerAddress != address) return;
        // A hidden/pin-only old server can have an open first-use form while AddServer is
        // active. Invalidate that exact form and all of its sensitive draft before accepting
        // a future, independently reviewed prompt. Never clear a different origin's prompt.
        ShowPasswordPrompt = false;
        _passwordPromptAuthority = null;
        SetSetupConnectionStage(SetupConnectionStage.None);
        if (_pendingLink?.ServerAddress == address)
        {
            _pendingLink = null;
            _pendingSelectedServer = null;
            ConnectionLinkText = string.Empty;
        }
        if (_pendingNewsNavigation?.Source.ServerAddress == address) _pendingNewsNavigation = null;
        _visibleConnectionErrorKey = null;
        RefreshConnectionErrorAvailability();
        if (ActiveContext is { IsConnected: true } current && current.ServerAddress != address)
        {
            _activeState = new DesktopConnectionState(DesktopConnectionStage.Connected, Context: current.Context);
            SetConnectionStatus(() => TextValue.Format(TextValue.Resource("ConnectionConnected"), current.ServerName));
        }
        else
        {
            _activeState = null;
            SetConnectionStatus(() => TextValue.Raw(string.Empty));
        }
        OnPropertyChanged(nameof(ShowPendingServerConnection));
        OnPropertyChanged(nameof(SetupConnectionAddress));
        ContinueServerConnectionCommand.NotifyCanExecuteChanged();
    }

    private void SetConnectionError(string key, bool keepPasswordPrompt = false, bool mutateState = true)
    {
        if (mutateState && _pendingLink is not null)
            _activeState = new DesktopConnectionState(DesktopConnectionStage.Error, key);
        _visibleConnectionErrorKey = key;
        if (!keepPasswordPrompt) SetSetupConnectionStage(SetupConnectionStage.None);
        RefreshConnectionErrorAvailability();
        ShowPasswordPrompt = keepPasswordPrompt;
        SetConnectionStatus($"ConnectionError_{key}");
        ConnectionForm?.RefreshAvailability();
    }

    private void RefreshConnectionErrorAvailability()
    {
        OnPropertyChanged(nameof(HasVisibleConnectionError));
        OnPropertyChanged(nameof(SetupConnectionErrorVisible));
        NotifyServerPanelError();
    }

    private static string GetErrorKey(AppApiException exception)
    {
        return exception.ServerCode switch
        {
            ApiErrorCodes.InvalidServerPassword => "InvalidServerPassword",
            ApiErrorCodes.ConnectionLinkExpired => "ConnectionLinkExpired",
            ApiErrorCodes.InvalidProfileCredential => "InvalidProfileCredential",
            ApiErrorCodes.ServerPasswordRequired => "ServerPasswordRequired",
            ApiErrorCodes.Kicked => "Kicked",
            ApiErrorCodes.Banned => "Banned",
            ApiErrorCodes.RateLimited => "RateLimited",
            "ServerIdentityMismatch" or "TlsCertificateInvalid" or "SecureProtocolRequired" or
                "PublicAddressRequired" or "DnsResolutionFailed" => exception.ServerCode,
            _ => exception.Code switch
            {
                AppApiError.InvalidAddress => "InvalidAddress",
                AppApiError.Timeout => "Timeout",
                AppApiError.Unreachable => "Unreachable",
                AppApiError.IncompatibleServer => "IncompatibleServer",
                _ => "RequestFailed"
            }
        };
    }

    private void RefreshConnectionStatus()
    {
        ConnectionStatusText = _connectionStatusFormatter?.Invoke() ?? (_visibleConnectionErrorKey is { } visibleError
            ? TextValue.Resource($"ConnectionError_{visibleError}")
            : _activeState?.Stage switch
            {
                DesktopConnectionStage.Checking => TextValue.Resource("ServerState_Checking"),
                DesktopConnectionStage.Preview => TextValue.Resource("ServerNetworkReady"),
                DesktopConnectionStage.PasswordRequired => TextValue.Resource("ServerState_PasswordRequired"),
                DesktopConnectionStage.Connected when _activeState.Context is { } context => TextValue.Format(
                    TextValue.Resource("ConnectionConnected"), context.ServerName),
                DesktopConnectionStage.Error when !string.IsNullOrWhiteSpace(_activeState.ErrorCode) =>
                    TextValue.Resource($"ConnectionError_{_activeState.ErrorCode}"),
                _ => TextValue.Resource("ConnectionEmpty")
            });
    }
}
