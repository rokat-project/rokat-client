using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Selects server contexts and handles their state changes.</summary>
public sealed partial class MainWindowViewModel
{
    private (ServerContextEntry Entry, Task? Teardown)? _explicitContextRemoval;
    private bool _selectingContext;
    private ServerContextEntry? _selectionDuringRestore;

    private async Task<bool> TrySelectContextAsync(ServerContextEntry? entry)
    {
        if (entry is null || !Contexts.Contains(entry)) return false;
        var origin = ActiveContext;
        if (!ReferenceEquals(origin, entry) && !await TryLeaveWorkspaceAsync(() =>
                ReferenceEquals(origin, ActiveContext) && Contexts.Contains(entry))) return false;
        SelectContext(entry);
        return ReferenceEquals(entry, ActiveContext);
    }

    private void SelectContext(ServerContextEntry? entry, bool explicitSelection = true)
    {
        if (entry is null || _contextManager is null) return;
        _selectingContext = true;
        try
        {
            if (!_contextManager.TrySetActive(entry.Key)) return;
            if (_restoringSavedContexts && explicitSelection) _selectionDuringRestore = entry;
            ApplySelectedContext(entry);
        }
        finally
        {
            _selectingContext = false;
        }
    }

    private void OnContextManagerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ServerContextManager.ActiveContext) || _selectingContext) return;
        if (_contextManager?.ActiveContext is not { } active)
        {
            if (Chat is not null) Chat = null;
            _activeState = null;
            NotifyContextSelection();
            return;
        }

        ApplySelectedContext(active);
    }

    private void ApplySelectedContext(ServerContextEntry entry)
    {
        CloseDirectMessagesWorkspace();
        IsDiscoveryOpen = false;
        CloseProfileCard();
        var context = entry.Context;
        RememberLastServer(context);

        Nickname = _localProfile.DisplayName;
        _ = ServerDetails.LoadAsync(context.ServerAddress, expectedInstance: context.InstanceId);
        _pendingSelectedServer = null;
        _pendingLink = new ConnectionLink(context.ServerAddress, null, context.PendingConnectionLinkCode);
        OnPropertyChanged(nameof(SetupConnectionAddress));
        ConnectionLinkText = new ConnectionLinkParser().Build(_pendingLink);
        _visibleConnectionErrorKey = null;
        RefreshConnectionErrorAvailability();
        ShowPasswordPrompt = false;
        SetSetupConnectionStage(entry switch
        {
            { SetupRequired: true, State: ServerContextState.PasswordRequired } =>
                SetupConnectionStage.PasswordRequired,
            { SetupRequired: true, ErrorCode: ServerSetupRequiredCode } => SetupConnectionStage.WaitingForCreator,
            _ => SetupConnectionStage.None
        });
        ShowPasswordPrompt = entry.State == ServerContextState.PasswordRequired;
        if (entry.IsConnected)
        {
            _activeState = new DesktopConnectionState(DesktopConnectionStage.Connected, Context: context);
            Chat = ChatFor(context);
            SetConnectionStatus(() => TextValue.Format(TextValue.Resource("ConnectionConnected"), context.ServerName));
        }
        else
        {
            Chat = null;
            _activeState = null;
            SetConnectionStatus(() => ActiveContextStatusText);
        }

        NotifyContextSelection();
    }

    private void RememberLastServer(ServerContext context)
    {
        if (_restoringSavedContexts && !ReferenceEquals(_selectionDuringRestore?.Context, context)) return;
        if (ShellPreferences.LastServerInstanceId == context.InstanceId &&
            ShellPreferences.LastServerAddress == context.ServerAddress.AbsoluteUri) return;
        ShellPreferences.LastServerInstanceId = context.InstanceId;
        ShellPreferences.LastServerAddress = context.ServerAddress.AbsoluteUri;
        ShellPreferences.Save();
    }

    private void OnContextAdded(object? sender, ServerContextEntry entry)
    {
        entry.PropertyChanged += OnContextEntryChanged;
        ObserveNetworkContext(entry);
    }

    private void OnContextRemoved(object? sender, ServerContextEntry entry)
    {
        entry.PropertyChanged -= OnContextEntryChanged;
        _failedChatStarts.Remove(entry.Context);
        _networkSync?.Directory.Forget(entry.InstanceId);
        _networkProfiles.Forget(entry.InstanceId);
        QueueNetworkChange();
        RetireServerSetup(entry);
        _directMessageService?.Detach(entry.Context);
        _profileDelivery.Forget(entry.Key);
        var teardown = RetireContextAsync(entry);
        if (_explicitContextRemoval is { } removal && ReferenceEquals(removal.Entry, entry))
            _explicitContextRemoval = (entry, teardown);
    }

    private async Task RetireContextAsync(ServerContextEntry entry)
    {
        try
        {
            var stopSession = StopContextSessionAsync(entry.Context);
            // Remove the old transport before a replacement can reuse the profile's chat key.
            var stopChat = StopChatAsync(entry.Context);
            var stopVoice = Voice?.DisconnectContextAsync(entry) ?? Task.CompletedTask;
            await Task.WhenAll(stopSession, stopChat, stopVoice).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "RetiredServerContext");
        }
    }

    private void OnContextEntryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is ServerContextEntry changed)
        {
            if (_failedChatStarts.Count != 0)
                _failedChatStarts.RemoveWhere(context => !IsCurrentChatContext(context));
            ObserveNetworkContext(changed);
            CardSession.ObserveContext(changed);
            if (changed.ErrorCode is ApiErrorCodes.SessionRevoked or ApiErrorCodes.SessionExpired
                or ApiErrorCodes.Banned)
                _newsController.Forget(changed.InstanceId);
            else if (string.IsNullOrEmpty(args.PropertyName))
                _newsController.Prune();
            if (changed is { IsConnected: true, SetupRequired: false })
            {
                _ = AttachDirectMessagesAsync(changed.Context);
                EnsureProfileSession(changed.Context);
            }
            else
            {
                var transientSessionFailure = changed is
                {
                    State: ServerContextState.Failed, Context.Session: not null,
                    ErrorCode: nameof(AppApiError.Unreachable) or nameof(AppApiError.Timeout)
                };
                _directMessageService?.Detach(changed.Context, transientSessionFailure);
                _profileDelivery.Invalidate(changed.Key);
            }

            // A refreshed session replaces the context instance; never keep the previous session's chat interactive.
            if (ReferenceEquals(changed, ActiveContext) && Chat is { } staleChat &&
                !ReferenceEquals(staleChat.SessionContext, changed.Context)) Chat = null;
        }

        if (ReferenceEquals(sender, ActiveContext))
        {
            RefreshUpdateNotices();
            RefreshServerSetup();
            RefreshServerPanelTarget();
            OnPropertyChanged(nameof(ActiveContextStatusText));
            RefreshConnectionErrorAvailability();
            RefreshProfilePresentation();
            RefreshShellState();
        }

        DisableContextCommand.NotifyCanExecuteChanged();
        DisconnectServerItemCommand.NotifyCanExecuteChanged();
        DeleteServerProfileCommand.NotifyCanExecuteChanged();
    }

    private void OnChatServerInfoChanged(Chat.TextChatViewModel chat, ServerInfoResponse info)
    {
        if (_lifetime.IsCancellationRequested) return;
        var entry = Contexts.FirstOrDefault(item =>
            item.InstanceId == info.InstanceId && item.ServerAddress == chat.ServerAddress);
        if (entry is null) return;
        PresentServerInfo(entry, info);
        if (ReferenceEquals(entry, ActiveContext) && ReferenceEquals(chat, Chat) &&
            AdministrationTarget is Administration.AdminChannelViewModel editor)
            editor.UpdateVoiceCapacity(info.MaximumVoiceParticipantsPerRoom, info.VoiceRoomCapacity);
    }

    private void PresentServerInfo(ServerContextEntry entry, ServerInfoResponse info)
    {
        entry.Context.ObserveRelease(info);
        ObserveNetworkContext(entry);
        DiscoveryVisibilityChanged?.Invoke(info.InstanceId, info is { SetupRequired: false, PasswordRequired: false, Network: { Enabled: true, Recommendations: true, Discoverable: true } });
        if (ReferenceEquals(entry, ActiveContext)) RefreshUpdateNotices();
        _contextManager?.UpdateServerName(entry.Key, info.Name);
        if (ServerItems.FirstOrDefault(item => ReferenceEquals(item.Entry, entry)) is { } navigation)
            _ = navigation.Artwork.UpdateAsync(info);
        if (ServerDetails.Address == entry.ServerAddress) _ = ServerDetails.UpdateAsync(info);
        if (_serverInformationDetails?.Address == entry.ServerAddress)
            _ = _serverInformationDetails.UpdateAsync(info);
        RefreshConnectionStatus();
    }

    private void NotifyContextSelection()
    {
        RefreshUpdateNotices();
        RefreshServerSetup();
        _channelLinkContextRevision++;
        if (ActiveContext is null) ServerDetails.Clear();
        RefreshProfilePresentation();
        if (ActiveContext is { IsConnected: true, SetupRequired: false } active &&
            _profiles.TryGetValue(active.Key, out var profile))
            _profileDelivery.Flush(active.Key, profile);
        Voice?.SelectContext(ActiveContext);
        OnPropertyChanged(nameof(ActiveContext));
        RefreshServerPanelTarget();
        OnPropertyChanged(nameof(ActiveContextStatusText));
        DeleteServerProfileCommand.NotifyCanExecuteChanged();
        RefreshConnectionErrorAvailability();
        DisableContextCommand.NotifyCanExecuteChanged();
        RemoveContextCommand.NotifyCanExecuteChanged();
        ReconnectContextCommand.NotifyCanExecuteChanged();
        ContinueServerConnectionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowPendingServerConnection));
    }

    private static TextValue LocalizedContextError(string errorCode)
    {
        return errorCode switch
        {
            ApiErrorCodes.SessionRevoked or ApiErrorCodes.SessionExpired => TextValue.Resource("ServerSessionExpired"),
            ApiErrorCodes.Banned => TextValue.Resource("ConnectionError_Banned"),
            _ => TextValue.Resource($"ConnectionError_{errorCode}").Or("ConnectionError_RequestFailed")
        };
    }

    private bool CanChangeContext()
    {
        return ActiveContext is not null && !IsBusy;
    }

    private bool CanDisableContext()
    {
        return ActiveContext?.IsEnabled == true && !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanChangeContext))]
    private Task ReconnectContextAsync() =>
        ActiveContext is { } entry ? ConnectContextAsync(entry, null) : Task.CompletedTask;

    private Task ConnectContextAsync(ServerContextEntry entry, ServerInfoResponse? reviewed)
    {
        var link = new ConnectionLinkParser().Build(new ConnectionLink(entry.ServerAddress, null,
            entry.Context.PendingConnectionLinkCode));
        return ActivateCoreAsync(link, null, reviewed, selectedServer: entry.Key);
    }

    [RelayCommand(CanExecute = nameof(CanDisableContext))]
    private Task DisableContextAsync()
    {
        return RequestServerLeaveAsync(ServerLeaveAction.Disconnect);
    }

    [RelayCommand(CanExecute = nameof(CanChangeContext))]
    private Task RemoveContextAsync()
    {
        return RequestServerLeaveAsync(ServerLeaveAction.Hide);
    }

    private async Task ChangeContextAsync(ServerLeaveAction action, ServerContextEntry entry, Guid? userId = null)
    {
        if (_contextManager is null || !Contexts.Contains(entry)) return;
        try
        {
            await _connectionOperationGate.WaitAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }

        var serverName = entry.ServerName;
        try
        {
            var deleteProfile = action == ServerLeaveAction.DeleteProfile;
            if (!Contexts.Contains(entry) ||
                (deleteProfile && (entry.UserId != userId || !CanApplyServerLeave(entry, action)))) return;

            IsBusy = true;
            if (action != ServerLeaveAction.Disconnect)
            {
                _explicitContextRemoval = (entry, null);
                if (deleteProfile)
                {
                    ServerProfileDeletionSuccess = null;
                    ServerProfileDeletionError = null;
                    await _contextManager.DeleteProfileAsync(entry, _lifetime.Token).ConfigureAwait(true);
                    ServerProfileDeletionSuccess = TextValue.Resource("ServerProfileDeleted", serverName);
                }
                else
                {
                    await _contextManager.HideAsync(entry, _lifetime.Token).ConfigureAwait(true);
                }

                if (_explicitContextRemoval is { Teardown: { } teardown })
                    await teardown.ConfigureAwait(true);
            }
            else
            {
                _newsController.Forget(entry.InstanceId);
                await StopContextSessionAsync(entry.Context).ConfigureAwait(true);
                if (Voice is not null) await Voice.DisconnectContextAsync(entry).ConfigureAwait(true);
                await StopChatAsync(entry.Context).ConfigureAwait(true);
                await _contextManager.DisableAsync(entry, _lifetime.Token).ConfigureAwait(true);
            }

            // ActiveContext changes already applied the selection, including any made during logout.
            if (_contextManager.ActiveContext is null)
            {
                Chat = null;
                _activeState = null;
                if (deleteProfile)
                    SetConnectionStatus("ServerProfileDeleted", serverName);
                else
                    SetConnectionStatus(action == ServerLeaveAction.Hide ? "ServerHidden" : "ServerDisconnected");
                ShowPasswordPrompt = false;
                SetSetupConnectionStage(SetupConnectionStage.None);
                NotifyContextSelection();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SavedServerContext");
            if (action == ServerLeaveAction.DeleteProfile)
                ServerProfileDeletionError = TextValue.Resource(
                    exception is AppApiException { ServerCode: ApiErrorCodes.Forbidden }
                        ? "ServerProfileDeleteForbidden"
                        : "ServerProfileDeleteFailed", serverName);
            else
                SetConnectionError(action == ServerLeaveAction.Hide ? "RemoveServerFailed" : "RequestFailed",
                    mutateState: false);
        }
        finally
        {
            _explicitContextRemoval = null;
            IsBusy = false;
            _connectionOperationGate.Release();
        }
    }
}
