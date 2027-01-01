using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Http;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Servers;
using Rokat.Desktop.Services.Images;
using Serilog;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Owns server identity, bounded icon and cover loading, and latency monitoring while its card is visible.</summary>
public sealed partial class ServerDetailsViewModel(
    Func<Uri, CancellationToken, Task<ServerInfoResponse>> readInfo,
    HttpClient? artworkClient = null)
    : ObservableObject, IServerArtwork, IDisposable
{
    private readonly ServerLatencyProbe _probe = new();

    private readonly HttpClient _images = artworkClient ?? new HttpClient(AppHttpResilience.CreateBufferedHandler(
            ServerHttpTransport.CreatePreviewHandler(),
            TimeSpan.FromSeconds(5),
            Math.Max(ServerAppearanceLimits.BannerStoredBytes, ProfileConstants.MaximumBannerUploadBytes)))
    { Timeout = Timeout.InfiniteTimeSpan };

    private CancellationTokenSource? _load, _monitor;
    private bool _monitoring, _disposed;
    private string? _bannerUrl;
    private string? _coverUrl;
    private Func<string, Task>? _clipboardTextWriter;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyConnectionLinkCommand))]
    [NotifyPropertyChangedFor(nameof(TransportLabel), nameof(EncryptionProtocol))]
    public partial Uri? Address { get; private set; }

    private static bool UsesTls(Uri? address) => address?.Scheme == Uri.UriSchemeHttps;
    internal static TextValue GetTransportLabel(Uri? address) => TextValue.Resource(UsesTls(address)
        ? "ConnectionTransportHttps" : "ConnectionTransportNoise");
    public TextValue TransportLabel => GetTransportLabel(Address);
    public string EncryptionProtocol => UsesTls(Address) ? "TLS" : "Noise";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInitialLoading), nameof(IsBannerLoading), nameof(IsCoverLoading),
        nameof(ShowCoverFrame))]
    private partial ServerInfoResponse? Info { get; set; }
    internal ServerInfoResponse? VerifiedInfo => Info;

    [ObservableProperty] public partial Bitmap? Banner { get; private set; }
    [ObservableProperty] public partial ProfileAvatarContent? BannerContent { get; private set; }
    [ObservableProperty] public partial ProfileAvatarContent? CoverContent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInitialLoading), nameof(IsBannerLoading), nameof(IsCoverLoading),
        nameof(ShowCoverFrame))]
    public partial bool IsLoading { get; private set; }

    public bool IsInitialLoading => IsLoading && Info is null;
    public bool IsBannerLoading => IsLoading && !HasBanner && !string.IsNullOrEmpty(Info?.BannerUrl);
    public bool IsCoverLoading => IsLoading && !HasCover && !string.IsNullOrEmpty(Info?.CoverUrl);
    public bool ShowCoverFrame => HasCoverBackground || IsCoverLoading;
    [ObservableProperty] public partial bool LoadFailed { get; private set; }

    [ObservableProperty]
    public partial TextValue PingText { get; private set; } = TextValue.Resource("ServerPingMeasuring");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCopyLinkError))]
    public partial TextValue CopyLinkStatus { get; private set; } = string.Empty;
    public bool IsCopyLinkError => CopyLinkStatus.ResourceKey == "UiLinkCopyFailed";

    [RelayCommand]
    private void DismissCopyLinkStatus()
    {
        CopyLinkStatus = string.Empty;
    }

    public void SetClipboardTextWriter(Func<string, Task>? writer)
    {
        _clipboardTextWriter = writer;
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
    }

    private bool CanCopyConnectionLink()
    {
        return !_disposed && HasInfo && Address is not null && _clipboardTextWriter is not null;
    }

    [RelayCommand(CanExecute = nameof(CanCopyConnectionLink))]
    private async Task CopyConnectionLinkAsync()
    {
        if (!CanCopyConnectionLink()) return;
        var address = Address!;
        CopyLinkStatus = string.Empty;
        try
        {
            var link = await ConnectionLinkParser.BuildForSharingAsync(address);
            if (!CanCopyConnectionLink() || Address != address) return;
            await _clipboardTextWriter!(link);
            if (!_disposed && Address == address)
            {
                CopyLinkStatus = TextValue.Resource("UiLinkCopied");
            }
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "CopyServerConnectionLink");
            if (!_disposed && Address == address)
            {
                CopyLinkStatus = TextValue.Resource("UiLinkCopyFailed");
            }
        }
    }

    [ObservableProperty] public partial TextValue PingHint { get; private set; } = TextValue.Resource("ServerPingHint");
    public bool HasInfo => Info is not null;
    public bool SetupRequired => Info?.SetupRequired == true;
    public TextValue SetupRequiredText => TextValue.Resource("ServerSetupRequired");
    public bool HasBanner => Banner is not null || BannerContent is not null;
    public bool HasCover => CoverContent is not null;
    public bool HasHeaderArtwork => HasBanner || HasCover;
    public bool HasSolidCover => !HasCover && Color.TryParse(Info?.CoverColor, out var color) && color.A == 255;
    public bool HasCoverBackground => HasCover || HasSolidCover;
    public bool ShowDefaultCoverDots => !HasCover && !HasSolidCover && string.IsNullOrEmpty(Info?.CoverUrl);

    public string? CoverColor => Info?.CoverColor;

    public ProfileCropDto? CoverCrop => Info?.CoverCrop;
    public string Name => Info?.Name ?? string.Empty;
    public bool HasVersion => !string.IsNullOrWhiteSpace(Info?.Version);
    public TextValue VersionText => Info?.Version ?? string.Empty;
    public string Description => Info?.Description ?? string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string Rules => Info?.Rules ?? string.Empty;
    public bool HasRules => !string.IsNullOrWhiteSpace(Rules);
    public bool HasOnlineCount => Info?.OnlineCount is not null;
    public bool HasMemberCount => Info?.MemberCount is not null;
    public bool HasMemberCounts => HasOnlineCount || HasMemberCount;
    public TextValue OnlineCountText => Info?.OnlineCount?.ToString("N0") ?? string.Empty;
    public TextValue MemberCountText => Info?.MemberCount?.ToString("N0") ?? string.Empty;

    public TextValue PasswordText => TextValue.Resource(Info?.PasswordRequired == true
        ? "ServerEntryPassword"
        : "ServerEntryOpen");

    public TextValue MicrophoneText => !HasCapability("voice")
        ? TextValue.Resource("ServerFeatureDisabled")
        : Info?.MediaQuality is { } quality
            ? TextValue.Resource("ServerMicrophoneLimit", quality.MaximumMicrophoneBitrateKbps)
            : TextValue.Resource("ServerLimitUnknown");

    public TextValue ScreenText => !HasCapability("screen_share")
        ? TextValue.Resource("ServerFeatureDisabled")
        : ScreenQuality is { } quality
            ? TextValue.Resource("ServerScreenLimit", quality.Width, quality.Height, quality.FramesPerSecond)
            : TextValue.Resource("ServerLimitUnknown");

    private ScreenShareQualityDto? ScreenQuality => HasCapability("screen_share") &&
                                                    Info?.MediaQuality is { } quality &&
                                                    Enum.IsDefined(quality.MaximumScreenSharePreset)
        ? MediaQualityPolicy.GetPreset(quality.MaximumScreenSharePreset).Quality
        : null;

    public bool HasScreenBitrate => ScreenQuality is not null;

    public TextValue ScreenBitrateText => ScreenQuality is { } quality
        ? TextValue.Resource("ServerScreenBitrateLimit", quality.BitrateKbps / 1000d)
        : TextValue.Resource("ServerLimitUnknown");

    private bool HasCapability(string value)
    {
        return Info?.Capabilities.Contains(value) == true;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Info):
                OnInfoChanged();
                break;
            case nameof(Banner):
            case nameof(BannerContent):
                OnPropertyChanged(nameof(IsBannerLoading));
                OnPropertyChanged(nameof(HasBanner));
                OnPropertyChanged(nameof(HasHeaderArtwork));
                break;
            case nameof(CoverContent):
                OnCoverContentChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }

    private void OnInfoChanged()
    {
        RefreshNetworkParticipation();
        foreach (var name in new[]
                 {
                     nameof(HasInfo), nameof(SetupRequired), nameof(Name), nameof(HasVersion), nameof(VersionText),
                     nameof(Description),
                     nameof(HasDescription), nameof(Rules),
                     nameof(HasOnlineCount), nameof(HasMemberCount), nameof(HasMemberCounts),
                     nameof(OnlineCountText), nameof(MemberCountText),
                     nameof(HasRules), nameof(PasswordText), nameof(MicrophoneText), nameof(ScreenText),
                     nameof(HasScreenBitrate), nameof(ScreenBitrateText),
                     nameof(CoverCrop), nameof(HasCoverBackground), nameof(HasSolidCover),
                     nameof(ShowDefaultCoverDots),
                     nameof(CoverColor)
                 })
            OnPropertyChanged(name);
        CopyConnectionLinkCommand.NotifyCanExecuteChanged();
    }

    private void OnCoverContentChanged()
    {
        OnPropertyChanged(nameof(ShowCoverFrame));
        OnPropertyChanged(nameof(IsCoverLoading));
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(HasHeaderArtwork));
        OnPropertyChanged(nameof(HasCoverBackground));
        OnPropertyChanged(nameof(HasSolidCover));
        OnPropertyChanged(nameof(ShowDefaultCoverDots));
    }

    public async Task LoadAsync(Uri address, ServerInfoResponse? info = null, Guid? expectedInstance = null)
    {
        if (_disposed) return;
        StopLoading();
        var cancellation = _load = new CancellationTokenSource();
        IsLoading = true;
        LoadFailed = false;
        Address = address;
        CopyLinkStatus = string.Empty;
        Info = expectedInstance is null || info?.InstanceId == expectedInstance ? info : null;
        _bannerUrl = null;
        _coverUrl = null;
        ReplaceBanner(null);
        CoverContent = null;
        PingText = TextValue.Resource("ServerPingMeasuring");
        PingHint = TextValue.Resource("ServerPingHint");
        try
        {
            var loaded = info ?? await readInfo(address, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (expectedInstance.HasValue && expectedInstance != loaded.InstanceId)
                throw new AppApiException(AppApiError.RequestFailed, "InvalidInstance");
            Info = loaded;
            _networkStatusKnown = true;
            RefreshNetworkParticipation();
            StartMonitoring();
            try
            {
                await Task.WhenAll(LoadBannerAsync(loaded.BannerUrl, cancellation.Token),
                    LoadCoverAsync(loaded.CoverUrl, cancellation.Token));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Log.Logger.WriteSafeFailure(exception, "LoadServerArtwork", LogEventLevel.Debug,
                    instanceId: loaded.InstanceId);
                /* Missing artwork does not invalidate the server identity or its latency. */
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                Log.Logger.WriteSafeFailure(exception, "LoadServerDetails",
                    instanceId: info?.InstanceId);
                LoadFailed = true;
                PingText = TextValue.Resource("ServerPingNoResponse");
            }
        }
        finally
        {
            if (ReferenceEquals(_load, cancellation))
            {
                _load = null;
                IsLoading = false;
            }

            cancellation.Dispose();
        }
    }

    public void SetMonitoring(bool enabled)
    {
        _monitoring = enabled;
        if (!enabled)
        {
            StopMonitoring();
            PingText = TextValue.Resource("ServerPingStale");
        }
        else
        {
            StartMonitoring();
        }
    }

    public async Task UpdateAsync(ServerInfoResponse info)
    {
        if (_disposed || info.InstanceId != Info?.InstanceId) return;
        // A Hub update refreshes presentation only. The current peer identity belongs to the verified connection.
        info = info with { IdentityKey = Info.IdentityKey };
        Info = info;
        _networkStatusKnown = true;
        RefreshNetworkParticipation();
        if ((_bannerUrl != info.BannerUrl || _coverUrl != info.CoverUrl) && Address is { } address)
            await LoadAsync(address, info);
    }

    private void StartMonitoring()
    {
        if (!_monitoring || _disposed || _monitor is not null || !HasInfo || Address is null) return;
        PingText = TextValue.Resource("ServerPingMeasuring");
        var cancellation = _monitor = new CancellationTokenSource();
        _ = MonitorAsync(Address, cancellation);
    }

    private async Task MonitorAsync(Uri address, CancellationTokenSource cancellation)
    {
        var monitorFailureLogged = false;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var milliseconds = await _probe.MeasureAsync(address, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    monitorFailureLogged = false;
                    PingText = milliseconds < 1
                        ? TextValue.Resource("ServerPingUnderOne")
                        : TextValue.Resource("UiMilliseconds", Math.Round(milliseconds));
                    PingHint = TextValue.Resource("ServerPingMeasuredAt", DateTimeOffset.Now.ToString("T", System.Globalization.CultureInfo.CurrentCulture));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    if (!cancellation.IsCancellationRequested && !_disposed)
                    {
                        if (!monitorFailureLogged)
                        {
                            Log.Logger.WriteSafeFailure(exception, "MeasureServerLatency",
                                instanceId: Info?.InstanceId);
                            monitorFailureLogged = true;
                        }

                        PingText = TextValue.Resource("ServerPingNoResponse");
                        PingHint = TextValue.Resource("ServerPingHint");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task LoadBannerAsync(string? url, CancellationToken ct)
    {
        _bannerUrl = url;
        var content = await ReadArtworkAsync(url, ServerAppearanceLimits.BannerStoredBytes, ct);
        if (content is null) return;
        var (banner, animation) = await ServerBannerImageProcessor.DecodeStoredPreviewAsync(content, ct);
        if (ct.IsCancellationRequested || _disposed) banner?.Dispose();
        else ReplaceBanner(banner, animation);
    }

    private async Task LoadCoverAsync(string? url, CancellationToken ct)
    {
        _coverUrl = url;
        var content = await ReadArtworkAsync(url, ProfileConstants.MaximumBannerUploadBytes, ct);
        if (content is null) return;
        var cover = await ServerCoverImageProcessor.FromBytesAsync(content, ct);
        if (!ct.IsCancellationRequested && !_disposed) CoverContent = cover;
    }

    private async Task<byte[]?> ReadArtworkAsync(string? url, int maximumBytes, CancellationToken ct)
    {
        if (Address is not { } address || string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(address, url, out var uri) ||
            uri.Scheme != address.Scheme || uri.Host != address.Host || uri.Port != address.Port ||
            !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var content = await AppHttpResilience.ReadBytesAsync(_images, uri, maximumBytes, ct);
        return content.Bytes;
    }

    private void ReplaceBanner(Bitmap? banner, ProfileAvatarContent? animation = null)
    {
        var previous = Banner;
        BannerContent = animation;
        Banner = banner;
        previous?.Dispose();
    }

    private void StopLoading()
    {
        _load?.Cancel();
        StopMonitoring();
    }

    private void StopMonitoring()
    {
        _monitor?.Cancel();
        _monitor = null;
    }

    public void Clear()
    {
        StopLoading();
        Info = null;
        Address = null;
        CopyLinkStatus = string.Empty;
        _bannerUrl = null;
        _coverUrl = null;
        ReplaceBanner(null);
        CoverContent = null;
        IsLoading = false;
        LoadFailed = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clipboardTextWriter = null;
        Clear();
        _probe.Dispose();
        _images.Dispose();
    }
}
