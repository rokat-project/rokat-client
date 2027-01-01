using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.Services.Statistics;
using Rokat.Desktop.SingleInstance;
using Rokat.Contracts.Security;

namespace Rokat.Desktop.ViewModels.Onboarding;

public sealed partial class OnboardingViewModel
{
    private readonly NetworkRecoveryService? _networkRecovery;
    private NetworkRestorePlan? _networkPlan;
    private readonly Func<Uri, CancellationToken, Task<ServerInfoResponse>>? _readServer;
    private readonly Func<ConnectionLink, string?, string, ServerInfoResponse?, CancellationToken, Task<ServerContext>>?
        _connectVerified;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowParticipation), nameof(OffersProfileSync), nameof(OffersRecommendations),
        nameof(OffersPublication), nameof(ParticipationTitle), nameof(NextLabel))]
    public partial ServerInfoResponse? ConnectionPreview { get; private set; }

    [ObservableProperty] public partial bool SyncProfileOnLogin { get; set; } = true;
    [ObservableProperty] public partial bool ParticipateOnLogin { get; set; } = true;
    public TextValue ParticipationTitle => TextValue.Resource(OffersProfileSync ? "ServerSupportsProfileSync" : "ServerNetworkBadge");
    public bool ShowParticipation => ConnectionPreview is { SetupRequired: false, Network.Enabled: true };
    public bool OffersProfileSync => ShowParticipation && ConnectionPreview?.Network?.Profiles == true;
    public bool OffersRecommendations => ShowParticipation && ConnectionPreview?.Network?.Recommendations == true;
    public bool OffersPublication => ShowParticipation && ConnectionPreview?.Network?.Publication == true;

    /// <summary>Displays an enabled server's choices before the first sign-in and checks them again on submission.</summary>
    private async Task<bool> ReviewParticipationAsync(ServerInfoResponse current, CancellationToken token)
    {
        var prior = ConnectionPreview;
        if (prior is not null && (current.InstanceId != prior.InstanceId || current.IdentityKey != prior.IdentityKey))
        {
            ConnectionPreview = null;
            ShowServerPassword = false;
            throw new AppApiException(AppApiError.InvalidResponse);
        }
        if (current is not { SetupRequired: false, Network.Enabled: true }) return true;
        if (prior?.Network != current.Network || prior.PasswordRequired != current.PasswordRequired)
        {
            if (prior is null)
            {
                var choices = await NetworkSyncService.StartupChoicesAsync(_store, null, null, token);
                SyncProfileOnLogin = choices.SyncEnabled;
                ParticipateOnLogin = choices.Participating;
            }
            token.ThrowIfCancellationRequested();
            ConnectionPreview = current;
            ShowServerPassword = current.PasswordRequired;
            return false;
        }
        if (OffersProfileSync || OffersRecommendations)
            await NetworkSyncService.StartupChoicesAsync(_store, OffersProfileSync ? SyncProfileOnLogin : null,
                OffersRecommendations ? ParticipateOnLogin : null, token);
        return true;
    }

    [ObservableProperty]
    public partial bool ShowNetworkCode { get; set; }
    public bool HasNetworkAvatar => NetworkAvatar is not null;
    public ProfileAvatarContent? NetworkAvatar => _networkPlan?.LocalCard?.Avatar;
    public ProfileCropDto? NetworkAvatarCrop => _networkPlan?.LocalCard?.AvatarCrop;
    public string? NetworkSource => _networkPlan?.SourceAddress;
    public bool ShowNetworkRecovery => Panel == WelcomePanel.Network && !IsImport;

    [ObservableProperty] public partial string NetworkAddress { get; set; } = "";
    [ObservableProperty] public partial string NetworkCode { get; set; } = "";
    [ObservableProperty] public partial string NetworkPreview { get; private set; } = "";
    [ObservableProperty] public partial bool HasNetworkPreview { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrbitScene))]
    public partial bool NetworkImported { get; private set; }

    partial void OnNetworkAddressChanged(string value)
    {
        if (!IsBusy && Error?.ResourceKey is ("UiInvalidServerAddress" or "NetworkRestoreInvalid" or "NetworkRestoreUnavailable"))
            Error = null;
    }

    partial void OnNetworkCodeChanged(string value)
    {
        if (!IsBusy && Error?.ResourceKey == "NetworkRestoreInvalid") Error = null;
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void ToggleNetworkRecovery()
    {
        if (!ShowNetworkRecovery || NetworkImported) return;
        if (_networkPlan is not null) ClearPreview();
        else Panel = WelcomePanel.Start;
        NetworkCode = string.Empty;
        ShowNetworkCode = false;
        Error = null;
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task FindNetworkProfileAsync() => RunAsync(async () =>
    {
        if (_networkRecovery is null || !ShowNetworkRecovery || HasNetworkPreview || _store.Exists) return;
        Uri? address = null;
        var input = NetworkAddress.Trim();
        if (new ConnectionLinkActivation(new ConnectionLinkParser()).TryParse(input, out var link))
            address = link?.ServerAddress;
        else if (ClientApplicationAddressPolicy.TryParseOrigin(input, out var parsed))
            address = parsed;
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address))
        {
            Error = TextValue.Resource("UiInvalidServerAddress");
            return;
        }
        try
        {
            var normalized = ServerContext.NormalizeAddress(address);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            _networkPlan = await _networkRecovery.PrepareAsync(normalized, NetworkCode, timeout.Token);
            NetworkCode = "";
            NetworkPreview = string.Format(Strings.Culture, Strings.Get("NetworkRestorePreview"), _networkPlan.Name,
                _networkPlan.UpdatedAt.ToLocalTime().ToString("g", Strings.Culture), _networkPlan.ConnectionCount);
            ShowNetworkCode = false;
            OnPropertyChanged(nameof(HasNetworkAvatar));
            OnPropertyChanged(nameof(NetworkAvatar));
            OnPropertyChanged(nameof(NetworkAvatarCrop));
            OnPropertyChanged(nameof(NetworkSource));
            HasNetworkPreview = true;
        }
        catch (ArgumentException)
        {
            Error = TextValue.Resource("UiInvalidServerAddress");
        }
        catch (AppApiException error) when (error.Code is AppApiError.Unreachable or AppApiError.Timeout ||
                                            error.ServerCode == "NetworkUnavailable" || error.StatusCode == 503)
        {
            Error = TextValue.Resource("NetworkRestoreUnavailable");
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            Error = TextValue.Resource("NetworkRestoreUnavailable");
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or CryptographicException or
                                      NetworkIdentityConflictException or AppApiException)
        {
            Error = TextValue.Resource("NetworkRestoreInvalid");
        }
    });

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task ImportNetworkProfileAsync() => RunAsync(async () =>
    {
        if (_networkPlan is not { } plan || _networkRecovery is null || !ShowNetworkRecovery) return;
        var token = _lifetime.Token;
        if (_store.Exists && !_profileVaultUnlocked)
        {
            Error = TextValue.Resource("OnboardingProfileExists");
            return;
        }
        var imported = await plan.ImportAsync(_store, token);
        var profiles = imported.Select(plan.LoginTarget).ToArray();
        _profileVaultUnlocked = true;
        InstallationImportMarker.Record();
        await DesktopProfileFiles.OpenAsync(_store, token);
        CredentialsReady = true;
        if (plan.LocalCard is { } card) await _profile.ApplyNetworkCardAsync(card, null, token);
        if (plan.Appearance is { } appearance)
            DesktopNetworkProfile.Apply(DesktopShellPreferences.Load(), appearance, null);
        WasImported = true;
        NetworkImported = true;
        Panel = WelcomePanel.Network;
        OnPropertyChanged(nameof(CredentialsReady));
        OnPropertyChanged(nameof(CanImportNewProfile));
        ProfileRestored?.Invoke(this, EventArgs.Empty);
        ClearPreview();
        await ConnectLinkedProfilesAsync(profiles);
    });

    private void ClearPreview()
    {
        _networkPlan?.Dispose();
        _networkPlan = null;
        NetworkPreview = "";
        ShowNetworkCode = false;
        OnPropertyChanged(nameof(HasNetworkAvatar));
        OnPropertyChanged(nameof(NetworkAvatar));
        OnPropertyChanged(nameof(NetworkAvatarCrop));
        OnPropertyChanged(nameof(NetworkSource));
        HasNetworkPreview = false;
    }
}
