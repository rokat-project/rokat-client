using Rokat.Client.Application.Network;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

public sealed partial class ServerDetailsViewModel
{
    private bool _networkStatusKnown;
    public bool NetworkStatusKnown => _networkStatusKnown && Info is { SetupRequired: false };
    public bool ShowNetworkBadge => NetworkStatusKnown && Info?.Network is { Enabled: true };
    public bool HasNetworkProfiles => NetworkStatusKnown && Info?.Network is { Enabled: true, Profiles: true };
    public bool HasNetworkRecommendations => NetworkStatusKnown && Info?.Network is { Enabled: true, Recommendations: true };
    public bool HasNetworkPublication => NetworkStatusKnown && Info?.Network is { Enabled: true, Publication: true };
    private NetworkCopyStatus? NetworkCopy => Info is { InstanceId: var id }
        ? DesktopNetwork.Status.Copies.FirstOrDefault(copy => copy.InstanceId == id)
        : null;
    public bool NetworkSyncIsActive => HasNetworkProfiles && DesktopNetwork.SyncEnabled &&
        NetworkCopy is not { State: NetworkCopyState.Deleted };
    public bool NetworkRecommendationsAreActive => HasNetworkRecommendations && DesktopNetwork.Participating;
    public bool HasNetworkDiscoveryFunctions => HasNetworkProfiles || HasNetworkRecommendations || HasNetworkPublication;
    public bool NetworkHasNoFeatures => ShowNetworkBadge && !HasNetworkDiscoveryFunctions;
    public bool NetworkOnlyPublication => HasNetworkPublication && !HasNetworkProfiles && !HasNetworkRecommendations;
    public bool ShowNetworkSyncData => NetworkSyncIsActive;
    public bool ShowNetworkRecommendationsData => NetworkRecommendationsAreActive;

    public string NetworkSyncStatusKey => !HasNetworkProfiles
        ? "ServerNetworkFunctionUnavailable"
        : !DesktopNetwork.SyncEnabled ? "ServerNetworkProfileSyncDisabled"
        : NetworkCopy is { State: NetworkCopyState.Deleted }
            ? "ServerNetworkProfileCopyDeleted" : "ServerNetworkProfileWillSync";

    public string NetworkRecommendationsStatusKey => !HasNetworkRecommendations
        ? "ServerNetworkFunctionUnavailable"
        : DesktopNetwork.Participating ? "ServerNetworkRecommendationsEnabled" : "ServerNetworkRecommendationsDisabled";

    public string NetworkPublicationStatusKey => HasNetworkPublication
        ? "ServerNetworkPublicationEnabled"
        : "ServerNetworkFunctionUnavailable";

    public TextValue NetworkSyncStatus => TextValue.Resource(NetworkSyncStatusKey);
    public TextValue NetworkRecommendationsStatus => TextValue.Resource(NetworkRecommendationsStatusKey);
    public TextValue NetworkPublicationStatus => TextValue.Resource(NetworkPublicationStatusKey);

    /// <summary>Refreshes Network disclosure when the user's local participation settings change.</summary>
    public void RefreshNetworkParticipation()
    {
        foreach (var name in new[]
                 {
                     nameof(NetworkStatusKnown), nameof(ShowNetworkBadge), nameof(HasNetworkProfiles), nameof(HasNetworkRecommendations),
                     nameof(HasNetworkPublication), nameof(NetworkSyncIsActive), nameof(NetworkRecommendationsAreActive),
                     nameof(HasNetworkDiscoveryFunctions), nameof(NetworkHasNoFeatures), nameof(NetworkOnlyPublication),
                     nameof(ShowNetworkSyncData), nameof(ShowNetworkRecommendationsData), nameof(NetworkSyncStatusKey),
                     nameof(NetworkRecommendationsStatusKey), nameof(NetworkPublicationStatusKey),
                     nameof(NetworkSyncStatus), nameof(NetworkRecommendationsStatus), nameof(NetworkPublicationStatus)
                 })
            OnPropertyChanged(name);
    }

    /// <summary>Hides a stale Network disclosure after an identity mismatch or an unsuccessful status refresh.</summary>
    public void InvalidateNetworkStatus(Uri address, Guid instanceId)
    {
        if (_disposed || Address != address || Info?.InstanceId != instanceId || !_networkStatusKnown) return;
        _networkStatusKnown = false;
        RefreshNetworkParticipation();
    }

    /// <summary>Restores the last verified Network disclosure without reloading server artwork.</summary>
    public void ConfirmNetworkStatus(Uri address, ServerInfoResponse info)
    {
        if (_disposed || Address != address || Info?.InstanceId != info.InstanceId) return;
        if (info.SetupRequired)
        {
            InvalidateNetworkStatus(address, info.InstanceId);
            return;
        }
        if (_networkStatusKnown && info.Network == Info.Network && info.PasswordRequired == Info.PasswordRequired) return;
        _networkStatusKnown = true;
        if (Info != info) Info = info;
        else RefreshNetworkParticipation();
    }
}
