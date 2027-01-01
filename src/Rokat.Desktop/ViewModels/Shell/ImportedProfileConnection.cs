using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Shell;

public sealed partial class DeviceServerStatus(ServerContextKey key, string serverName, string status) : ObservableObject
{
    public ServerContextKey Key { get; } = key;
    public string ServerName { get; } = serverName;
    [ObservableProperty] public partial string Status { get; set; } = status;
    [ObservableProperty] public partial bool IsSelected { get; set; } = true;
}

/// <summary>Holds the independent connection result and optional password for one imported server profile.</summary>
public sealed partial class ImportedProfileConnection(StoredServerContext profile) : ObservableObject
{
    private int _connecting;
    public StoredServerContext Profile { get; } = profile;
    public string DisplayName => string.IsNullOrWhiteSpace(Profile.ServerName)
        ? Profile.ServerAddress.Authority : Profile.ServerName;
    [ObservableProperty] public partial bool IsConnected { get; set; }
    [ObservableProperty] public partial bool NeedsRetry { get; set; }

    public bool TryBeginConnect() => Interlocked.CompareExchange(ref _connecting, 1, 0) == 0;
    public void EndConnect() => Interlocked.Exchange(ref _connecting, 0);

    [ObservableProperty] public partial string Password { get; set; } = string.Empty;
    [ObservableProperty] public partial string? Status { get; set; }
}
