using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Opens the add-server form and routes server-list actions from the shell.</summary>
public sealed partial class MainWindowViewModel
{
    public Servers.ServerDetailsViewModel ServerDetails { get; }
    private Func<string, Task>? _clipboardTextWriter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerPanelTitle), nameof(IsServerConnectionPanelVisible), nameof(ShowWelcomeDetails),
        nameof(ShowSetupConnection), nameof(SetupConnectionErrorVisible), nameof(ServerPanelIdentity),
        nameof(ServerPanelFeedback), nameof(ShowServerPanelDetails), nameof(ServerPanelHasActions))]
    public partial bool IsAddingServer { get; private set; }

    [ObservableProperty] public partial AddServerViewModel? AddServerForm { get; set; }

    public void SetClipboardTextWriter(Func<string, Task>? writer)
    {
        _clipboardTextWriter = writer;
        ServerDetails.SetClipboardTextWriter(writer);
        _serverInformationDetails?.SetClipboardTextWriter(writer);
        AddServerForm?.SetClipboardTextWriter(writer);
        if (AdministrationTarget is Administration.AdminUserViewModel adminUser)
            adminUser.SetClipboardTextWriter(writer);
    }

    [RelayCommand]
    private async Task CopyServerLinkAsync(Models.Video.ServerNavigationItem? item)
    {
        if (item is null || _clipboardTextWriter is null) return;
        try
        {
            var link = await ConnectionLinkParser.BuildForSharingAsync(item.Entry.ServerAddress, _lifetime.Token);
            if (!Contexts.Contains(item.Entry)) return;
            await _clipboardTextWriter(link).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "CopyServerLink");
            SetConnectionError("CopyServerLinkFailed", mutateState: false);
        }
    }

    private bool CanDisconnectServerItem(Models.Video.ServerNavigationItem? item)
    {
        return item?.Entry.IsEnabled == true && Contexts.Contains(item.Entry) && !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanDisconnectServerItem))]
    private Task DisconnectServerItemAsync(Models.Video.ServerNavigationItem? item)
    {
        return CanDisconnectServerItem(item)
            ? RequestServerLeaveAsync(ServerLeaveAction.Disconnect, item!.Entry)
            : Task.CompletedTask;
    }

    [RelayCommand]
    private Task RemoveServerItemAsync(Models.Video.ServerNavigationItem? item)
    {
        return item is null
            ? Task.CompletedTask
            : RequestServerLeaveAsync(ServerLeaveAction.Hide, item.Entry);
    }

    [RelayCommand]
    private void OpenAddServer()
    {
        AddServerForm?.Dispose();
        AddServerForm = new AddServerViewModel(_diagnostics, _activation, IsServerAlreadySaved,
            (link, info) => _contextManager is null
                ? Task.FromResult(false)
                : _contextManager.AddDiscoveredAsync(link, info, Nickname, preserveListedAddress: true,
                    cancellationToken: _lifetime.Token),
            ConnectAddedServerAsync, () => IsServerPanelOpen = false, _clipboardTextProvider, _clipboardTextWriter,
            _logger, _lifetime.Token, PresentDiagnosticExportAsync)
        {
            ReviewServerTrustChange = ReviewAddServerTrustChangeAsync
        };
        IsAddingServer = true;
        IsServerPanelOpen = true;
    }

    /// <summary>Opens an address change for the selected server without changing its saved route.</summary>
    [RelayCommand]
    private void ChangeServerAddress()
    {
        if (!ServerPanelTargetsSavedServer || IsBusy || ActiveContext is not { } entry ||
            string.IsNullOrWhiteSpace(entry.Context.ServerIdentityKey)) return;
        AddServerForm?.Dispose();
        AddServerForm = new AddServerViewModel(_diagnostics, _activation, IsServerAlreadySaved,
            (_, _) => Task.FromResult(Contexts.Contains(entry)),
            (link, info) => Contexts.Contains(entry)
                ? ActivateCoreAsync(new ConnectionLinkParser().Build(link), null, info, entry.Key)
                : Task.CompletedTask,
            () => IsServerPanelOpen = false, _clipboardTextProvider, _clipboardTextWriter,
            _logger, _lifetime.Token, PresentDiagnosticExportAsync)
        {
            ExpectedServer = (entry.InstanceId, entry.Context.ServerIdentityKey)
        };
        IsAddingServer = true;
        IsServerPanelOpen = true;
    }

    private Task ConnectAddedServerAsync(ConnectionLink link, ServerInfoResponse reviewed)
    {
        var key = new ServerContextKey(reviewed.InstanceId, link.ServerAddress);
        var entry = Contexts.FirstOrDefault(item => item.Key == key);
        // A moved instance still has its old saved address until login succeeds.
        return entry is not null
            ? SelectServerAsync(entry, reviewed)
            : ActivateCoreAsync(new ConnectionLinkParser().Build(link), null, reviewed);
    }

    [RelayCommand]
    private Task SelectServerItemAsync(Models.Video.ServerNavigationItem? item) => SelectServerAsync(item?.Entry, null);

    private async Task SelectServerAsync(ServerContextEntry? entry, ServerInfoResponse? reviewed)
    {
        if (entry is null || !Contexts.Contains(entry)) return;
        if (!await TryLeaveWorkspaceAsync(() => Contexts.Contains(entry))) return;
        if (IsHeaderWorkspaceOpen) ReturnToServer();
        if (IsServerConnecting && _pendingLink?.ServerAddress == entry.ServerAddress)
        {
            IsAddingServer = false;
            IsViewingServerInformation = false;
            IsServerPanelOpen = true;
            OnPropertyChanged(nameof(ActiveServerItem));
            return;
        }

        if (IsServerConnecting)
        {
            CancelServerConnection();
            try
            {
                await _connectionOperationGate.WaitAsync(_lifetime.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }

            _connectionOperationGate.Release();
            if (!Contexts.Contains(entry)) return;
        }

        IsAddingServer = false;
        IsViewingServerInformation = false;
        IsNewsOpen = false;
        InvalidateContentLinkNavigation();
        if (_restoringSavedContexts || !ReferenceEquals(ActiveContext, entry) ||
            entry.IsConnected && !ReferenceEquals(ChatFor(entry.Context), Chat))
            SelectContext(entry);
        if (!ReferenceEquals(ActiveContext, entry)) return;
        if (entry.IsConnected)
        {
            IsServerPanelOpen = false;
            return;
        }

        await ConnectContextAsync(entry, reviewed).ConfigureAwait(true);
    }

    private bool IsServerAlreadySaved(Uri address)
    {
        return _contextManager?.Contexts.Any(entry => entry.ServerAddress == ServerContext.NormalizeAddress(address)) ==
               true;
    }

    public void CompleteClosingAddServer()
    {
        if (IsAddingServer && IsServerPanelOpen) return;
        IsAddingServer = false;
        AddServerForm?.Dispose();
        AddServerForm = null;
    }

    partial void OnIsAddingServerChanged(bool value)
    {
        if (value || AddServerForm is null) return;
        AddServerForm.Suspend();
    }

    partial void OnIsServerPanelOpenChanged(bool value)
    {
        if (!value && ShowPasswordPrompt) ShowPasswordPrompt = false;
        if (AddServerForm is not { } form) return;
        if (value)
        {
            if (IsAddingServer && form.IsSuspended) OpenAddServer();
        }
        else
        {
            form.Suspend();
        }
    }
}
