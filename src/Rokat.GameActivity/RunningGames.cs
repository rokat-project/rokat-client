namespace Rokat.GameActivity;

public sealed record RunningGameProcess(int ProcessId, DateTimeOffset? StartedAt);

public sealed record RunningGameSnapshot(
    string ApplicationId,
    string Name,
    IReadOnlyList<RunningGameProcess> Processes)
{
    public bool OverlayEnabledByDefault { get; init; } = true;
}

/// <summary>Exposes only locally recognized running games, independently of published activity and RPC sessions.</summary>
public interface IRunningGameSource
{
    IReadOnlyList<RunningGameSnapshot> RunningGames { get; }
    event EventHandler? RunningGamesChanged;
    bool IsCurrentProcess(RunningGameProcess process);
}
