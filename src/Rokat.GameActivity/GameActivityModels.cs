namespace Rokat.GameActivity;

public enum GameActivitySource
{
    Process,
    Rpc
}

public sealed record GameActivitySnapshot(
    string ApplicationId,
    string Name,
    DateTimeOffset StartedAt,
    string? Details = null,
    string? State = null,
    string? LaunchUri = null,
    int? ProcessId = null,
    GameActivitySource Source = GameActivitySource.Process);

public sealed record GameProcessSnapshot(
    int ProcessId,
    string ExecutableName,
    string? ExecutablePath,
    DateTimeOffset? StartedAt,
    bool IsForeground);

public sealed record ManualGameMapping(
    string Id,
    string Name,
    IReadOnlyList<string> ExecutableNames,
    string? LaunchUri = null)
{
    public bool OverlayEnabledByDefault { get; init; } = true;
}

public interface IGameProcessScanner
{
    Task<IReadOnlyList<GameProcessSnapshot>> ScanAsync(Func<int, string, bool> needsMetadata,
        CancellationToken cancellationToken = default);

    bool IsCurrentProcess(int processId, DateTimeOffset startedAt);
}

public sealed record GameActivityOptions
{
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromSeconds(5);
    public bool EnableRpc { get; init; } = true;
    public bool EnableIpc { get; init; } = true;
    public bool EnableWebSocket { get; init; } = true;
    public bool EnableHttp { get; init; } = true;
    public int FirstTcpPort { get; init; } = 6463;
    public int LastTcpPort { get; init; } = 6472;
    public int MaxConnections { get; init; } = 16;
    public int MaxPayloadBytes { get; init; } = 65536;
}
