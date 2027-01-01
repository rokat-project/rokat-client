using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Shows a fresh public server card in the connection sidebar without changing the active workspace.</summary>
public sealed partial class MainWindowViewModel
{
    private Servers.ServerDetailsViewModel? _serverInformationDetails;

    public Servers.ServerDetailsViewModel DisplayedServerDetails =>
        IsViewingServerInformation ? _serverInformationDetails ?? ServerDetails : ServerDetails;

    public TextValue ServerPanelTitle =>
        TextValue.Resource(IsAddingServer ? AddServerForm?.IsChangingAddress == true ? "ChangeServerAddress" : "UiAddServer" :
            IsViewingServerInformation ? "ServerAbout" : "Connect");

    public bool IsServerConnectionPanelVisible => !IsAddingServer && !IsViewingServerInformation;

    public bool ServerPanelTargetsSavedServer => ActiveContext is { } active &&
                                                 (_pendingLink is null || active.ServerAddress == _pendingLink.ServerAddress);

    public bool ServerPanelHasConnectionDetails => ServerDetails is { HasInfo: true, Address: { } address } &&
                                                   address == (_pendingLink?.ServerAddress ?? ActiveContext?.ServerAddress);

    public bool ShowServerPanelDetails => !IsAddingServer && (IsViewingServerInformation ||
        (!ShowSetupConnection && ServerPanelHasConnectionDetails));

    public bool ServerPanelHasActions => ServerPanelTargetsSavedServer ||
        (ShowSetupConnection && ServerPanelHasConnectionDetails);

    public bool ServerPanelHasError => _visibleConnectionErrorKey is not null ||
                                       (ServerPanelTargetsSavedServer && HasVisibleConnectionError);

    public string ServerPanelIdentity
    {
        get
        {
            if (ShowSetupConnection) return SetupConnectionAddress;
            if (ServerPanelHasConnectionDetails && ServerDetails.VerifiedInfo is { Name.Length: > 0 } verified)
                return verified.Name;
            if (ServerPanelTargetsSavedServer) return ActiveContext?.DisplayName ?? string.Empty;
            if (_pendingLink is not { } link) return string.Empty;
            return string.IsNullOrWhiteSpace(link.DisplayName) ? link.ServerAddress.Authority : link.DisplayName;
        }
    }

    public bool IsServerPanelWaiting => IsServerConnecting ||
        (!ServerPanelHasError && (ShowSetupConnection || ShowPasswordPrompt ||
            ConnectionStatusText.ResourceKey is "ConnectionEmpty" or "ServerState_PasswordRequired" or "ServerState_Checking"));

    public TextValue? ServerPanelHint
    {
        get
        {
            if (ShowSetupConnection) return ShowSetupPassword ? null : TextValue.Resource("SetupConnectionWaitingHelp");
            if (ShowPasswordPrompt) return TextValue.Resource("ServerState_PasswordRequired");
            return ConnectionStatusText.ResourceKey == "ConnectionEmpty" ? ConnectionStatusText : null;
        }
    }

    public TextValue ServerPanelFeedback
    {
        get
        {
            if (IsServerConnecting) return TextValue.Resource("ServerState_Checking");
            if (!ShowSetupConnection) return ConnectionStatusText;
            if (!ShowSetupPassword) return TextValue.Resource("SetupConnectionWaitingHelp");
            return SetupConnectionErrorVisible ? ConnectionStatusText : TextValue.Raw(string.Empty);
        }
    }

    public TextValue ServerPanelConnectLabel => TextValue.Resource(ServerPanelHasError ? "UiRetryConnection" : "Connect");

    private void RefreshServerPanelTarget()
    {
        OnPropertyChanged(nameof(ServerPanelTargetsSavedServer));
        OnPropertyChanged(nameof(ServerPanelIdentity));
        NotifyServerPanelDetails();
        NotifyServerPanelError();
    }

    private void OnServerPanelDetailsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Servers.ServerDetailsViewModel.Address) or nameof(Servers.ServerDetailsViewModel.HasInfo))
            NotifyServerPanelDetails();
    }

    private void NotifyServerPanelDetails()
    {
        OnPropertyChanged(nameof(ServerPanelIdentity));
        OnPropertyChanged(nameof(ServerPanelHasConnectionDetails));
        OnPropertyChanged(nameof(ShowServerPanelDetails));
        OnPropertyChanged(nameof(ServerPanelHasActions));
    }

    private void NotifyServerPanelError()
    {
        OnPropertyChanged(nameof(ServerPanelHasError));
        OnPropertyChanged(nameof(ServerPanelConnectLabel));
        OnPropertyChanged(nameof(ServerPanelFeedback));
    }

    internal void CompleteHidingServerDetails()
    {
        if (IsAddingServer) IsViewingServerInformation = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedServerDetails), nameof(IsServerConnectionPanelVisible),
        nameof(ServerPanelTitle), nameof(ShowSetupConnection), nameof(SetupConnectionErrorVisible),
        nameof(ServerPanelIdentity), nameof(ServerPanelFeedback), nameof(ShowServerPanelDetails), nameof(ServerPanelHasActions))]
    public partial bool IsViewingServerInformation { get; private set; }

    [RelayCommand]
    private void OpenServerInformation(Models.Video.ServerNavigationItem? item)
    {
        var entry = item?.Entry ?? ActiveContext;
        if (entry is null || !Contexts.Contains(entry) || _lifetime.IsCancellationRequested) return;

        var details = _serverInformationDetails ??= new Servers.ServerDetailsViewModel((address, cancellationToken) =>
            _diagnostics.CheckAsync(address.AbsoluteUri, cancellationToken));
        if (_clipboardTextWriter is not null) details.SetClipboardTextWriter(_clipboardTextWriter);
        IsAddingServer = false;
        IsViewingServerInformation = true;
        IsServerPanelOpen = true;
        _ = details.LoadAsync(entry.ServerAddress, expectedInstance: entry.InstanceId);
    }

    partial void OnIsViewingServerInformationChanged(bool value)
    {
        if (value) return;
        _serverInformationDetails?.Dispose();
        _serverInformationDetails = null;
    }

    internal void CompleteClosingServerPanel()
    {
        if (IsServerPanelOpen) return;
        CompleteClosingAddServer();
        IsViewingServerInformation = false;
    }
}
