using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Network;
using Rokat.Client.Application.Network.Discovery;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Connects Network status, settings and discovery to the active desktop workspace.</summary>
public sealed partial class MainWindowViewModel : INetworkProjection
{
    private ProfileNetworkSync? _networkSync;
    private bool _networkDetached;
    private IReadOnlyList<(ServerTrustPin Pin, Guid UserId)> _replacedServers = [];
    private bool _codeOfferShown;

    public Profile.NetworkSettingsViewModel? NetworkSettings { get; private set; }
    internal bool FocusNetworkSection { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNetworkNoticeError))]
    public partial TextValue? NetworkNotice { get; private set; }
    public bool IsNetworkNoticeError => NetworkNotice?.ResourceKey == "NetworkLocalStateError";
    [ObservableProperty] public partial bool ShowCodeOffer { get; private set; }
    public object? RecoveryCodeOfferKey { get; private set; }
    internal event Action<Guid, bool>? DiscoveryVisibilityChanged;

    internal void ConfigureNetwork(INetworkApi api)
    {
        if (_profileCredentialStore is null || _connections is null || _contextManager is null) return;
        var service = new NetworkSyncService(_profileCredentialStore, api, _connections, this);
        var directory = new NetworkSessionDirectory(_apis.Application, Contexts, _lifetime.Token);
        directory.CapabilitiesChanged += PresentServerInfo;
        directory.SourceRejected += id => DiscoveryVisibilityChanged?.Invoke(id, false);
        directory.StatusChecked += UpdateNetworkDetails;
        _networkSync = new ProfileNetworkSync(service, directory, () => _restoringSavedContexts, _logger, _lifetime.Token);
        _networkSync.StatusChanged += _ => PublishNetworkStatus(service);
        _networkSync.ReadFailed += () => NetworkNotice = TextValue.Resource("NetworkLocalStateError");
        DesktopNetwork.Execute = RunNetworkActionAsync;
        DesktopNetwork.ReadCode = () => service.GetCodeAsync(_lifetime.Token);
        DesktopNetwork.CodeShown = async code =>
        {
            await service.MarkCodeShownAsync(code, _lifetime.Token);
            if (_networkDetached) return;
            ShowCodeOffer = false;
            DesktopNetwork.Publish(service.Status);
        };
    }

    private void UpdateNetworkDetails(Uri address, Guid instanceId, ServerInfoResponse? info)
    {
        if (info is null)
        {
            ServerDetails.InvalidateNetworkStatus(address, instanceId);
            _serverInformationDetails?.InvalidateNetworkStatus(address, instanceId);
            return;
        }

        ServerDetails.ConfirmNetworkStatus(address, info);
        _serverInformationDetails?.ConfirmNetworkStatus(address, info);
    }

    private void QueueNetworkChange() => _networkSync?.QueueChange();

    private void ObserveNetworkContext(ServerContextEntry entry)
    {
        if (_networkSync?.Directory.Observe(entry) == true) _networkSync.QueueChange();
    }

    private async Task RunNetworkActionAsync(NetworkAction action, Guid? id, string? code)
    {
        if (_networkSync is not { } sync) throw new InvalidOperationException();
        if (action == NetworkAction.ExportZip)
        {
            EnsureProfileExport();
            if (ProfileExport?.ExportCommand.CanExecute(null) == true)
                await ProfileExport.ExportCommand.ExecuteAsync(null);
            if (ProfileExport?.StatusIsError == true) throw new IOException("Profile archive failed.");
            return;
        }

        await sync.ExecuteAsync(action, id, code);
    }

    private void PublishNetworkStatus(NetworkSyncService service)
    {
        if (_networkDetached) return;
        if (!ReferenceEquals(_replacedServers, service.ReplacedServers))
        {
            _replacedServers = service.ReplacedServers;
            foreach (var (pin, userId) in _replacedServers)
            {
                ForgetServerPreferences(pin);
                ForgetServerFiles(pin, userId);
            }
        }
        DeviceSettings?.UpdateRegistrations(service.Registrations);
        PresentNetworkStatus(service.Status, service.ShouldOfferCode);
    }

    internal void PresentNetworkStatus(NetworkStatus status, bool offerCode)
    {
        var previous = DesktopNetwork.Status;
        if (previous with { Copies = status.Copies } != status || !previous.Copies.SequenceEqual(status.Copies))
            DesktopNetwork.Publish(status);
        if (!status.CodeReminder || !status.SyncEnabled)
        {
            _codeOfferShown = false;
            ShowCodeOffer = false;
        }
        else if (status.AvailableCount == 0) ShowCodeOffer = false;
        else if (offerCode && !_codeOfferShown)
        {
            _codeOfferShown = true;
            RecoveryCodeOfferKey = new object();
            OnPropertyChanged(nameof(RecoveryCodeOfferKey));
            ShowCodeOffer = true;
        }

        if (status.RequiresAttention && !previous.RequiresAttention)
            NetworkNotice = TextValue.Resource("ProfileSyncNeedsAttention");
        else if (!status.RequiresAttention) NetworkNotice = null;
    }

    [RelayCommand]
    private void DismissNetworkNotice() => NetworkNotice = null;

    [RelayCommand]
    private void DismissCodeOffer() => ShowCodeOffer = false;

    [RelayCommand]
    private void RevealRecoveryCode()
    {
        if (!ShowCodeOffer) return;
        DismissCodeOffer();
        OpenNetworkSettingsPage();
        NetworkSettings?.LoadCodeCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenNetworkSettings()
    {
        OpenNetworkSettingsPage();
        DismissNetworkNotice();
    }

    private void OpenNetworkSettingsPage()
    {
        SettingsTab = "devices";
        FocusNetworkSection = true;
        IsSettingsOpen = true;
        OnPropertyChanged(nameof(FocusNetworkSection));
    }

    internal ReadOnlyMemory<byte> NetworkVoteSeed => _networkSync?.Service.VoteSeed ?? ReadOnlyMemory<byte>.Empty;

    internal Task<IReadOnlyList<NetworkDiscoverySource>> ReadDiscoverySourcesAsync(CancellationToken token) =>
        _networkSync is { } sync
            ? sync.Directory.ReadDiscoverySourcesAsync(sync.Service, token)
            : Task.FromResult<IReadOnlyList<NetworkDiscoverySource>>([]);

    internal async Task ShowDiscoveredServerAsync(Uri address, Guid? expectedInstance, string? expectedKey = null)
    {
        if (_lifetime.IsCancellationRequested) return;
        // A known instance is opened via its existing trusted route. Discovery cannot replace that route.
        var saved = Contexts.FirstOrDefault(entry => expectedInstance is { } id
            ? entry.InstanceId == id : entry.ServerAddress == address);
        if (saved is not null)
        {
            InvalidateContentLinkNavigation();
            IsAddingServer = false;
            IsViewingServerInformation = false;
            IsNewsOpen = false;
            SelectContext(saved);
            IsDiscoveryOpen = false;
            IsServerPanelOpen = !saved.IsConnected;
            return;
        }
        OpenAddServer();
        if (AddServerForm is { } target) await target.PreviewDiscoveredAsync(address, expectedInstance, expectedKey: expectedKey);
    }

    private async Task StopNetworkAsync()
    {
        NetworkSettings?.Dispose();
        NetworkSettings = null;
        if (_networkSync is not { } sync || _networkDetached) return;
        _networkDetached = true;
        DesktopNetwork.Execute = null;
        DesktopNetwork.ReadCode = null;
        DesktopNetwork.CodeShown = null;
        DesktopNetwork.Publish(NetworkStatus.Initial);
        _networkProfiles.Clear();
        await sync.StopAsync();
    }
}
