using Rokat.Client.Application.Network;

namespace Rokat.Desktop;

/// <summary>Shares the active profile's non-secret settings with the connection panel and the desktop shell.</summary>
internal static class DesktopNetwork
{
    public static NetworkStatus Status { get; private set; } = NetworkStatus.Initial;
    public static bool SyncEnabled => Status.SyncEnabled;
    public static bool Participating => Status.Participating;
    public static event Action? Changed;
    internal static Func<NetworkAction, Guid?, string?, Task>? Execute { get; set; }
    internal static Func<string, Task>? CodeShown { get; set; }
    internal static Func<Task<string?>>? ReadCode { get; set; }
    public static Task<string?> GetCodeAsync() => ReadCode?.Invoke() ?? Task.FromResult<string?>(null);

    public static Task RunAsync(NetworkAction action, Guid? instanceId = null, string? code = null) =>
        Execute?.Invoke(action, instanceId, code) ?? Task.FromException(new InvalidOperationException());

    internal static void Publish(NetworkStatus status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
