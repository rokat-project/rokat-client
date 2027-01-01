using Rokat.GameActivity.Catalog;

namespace Rokat.GameActivity;

/// <summary>Owns observed game lifetimes and selects activity by foreground history with explicit scan facts and time.</summary>
internal sealed class GameActivitySelection
{
    private readonly Dictionary<ObservationKey, ObservationState> _observations = [];

    public GameActivitySelectionResult Select(IReadOnlyList<GameProcessSnapshot> processes,
        IReadOnlyCollection<RpcActivity> rpc, ManualGameMappings mappings, GameCatalog catalog,
        long processScanVersion, DateTimeOffset now)
    {
        var candidates = new List<Candidate>();
        var seen = new HashSet<ObservationKey>();
        var rpcByProcess = GetLatestRpcByProcess(rpc);
        Dictionary<int, GameProcessSnapshot>? processesById = null;
        HashSet<int>? candidateProcessIds = null;
        var recognized = new List<(string Id, string Name, bool OverlayDefault, RunningGameProcess Process)>();
        foreach (var process in processes)
        {
            var manual = mappings.FindForProcess(process);
            var detected = catalog.FindForProcess(process);
            var game = manual ?? detected;
            if (game is null) continue;
            // Renaming a known executable must not silently enable an incompatible overlay.
            recognized.Add((game.Id, game.Name, detected?.OverlayEnabledByDefault ?? true,
                new RunningGameProcess(process.ProcessId, process.StartedAt)));
            // Missing kernel identity cannot carry an observed start into a later scan.
            var key = new ObservationKey(game.Id, process.ProcessId, RpcOnly: false,
                process.StartedAt?.UtcTicks, process.StartedAt is null ? processScanVersion : null);
            var state = GetOrCreateState(key, ValidStart(process.StartedAt, now), seen);
            if (process.IsForeground) state.LastForeground = now;
            var source = rpcByProcess?.GetValueOrDefault(process.ProcessId);
            if (source?.StartedAt is { } rpcStart) state.StartedAt = rpcStart;
            var activity = new GameActivitySnapshot(game.Id,
                manual is not null || string.IsNullOrWhiteSpace(source?.Name) ? game.Name : source.Name.Trim(),
                state.StartedAt, source?.Details, source?.State,
                ManualGameMappings.IsSafeLaunchUri(game.LaunchUri) ? game.LaunchUri : null,
                process.ProcessId, source is null ? GameActivitySource.Process : GameActivitySource.Rpc);
            candidates.Add(new Candidate(activity, process.IsForeground, state.LastForeground,
                source?.UpdatedAt ?? state.StartedAt));
            if (source is not null)
                (candidateProcessIds ??= []).Add(process.ProcessId);
        }

        foreach (var source in rpc)
        {
            if (source.ProcessId is > 0 and var processId)
            {
                if (rpcByProcess is null || !rpcByProcess.TryGetValue(processId, out var latest) ||
                    !ReferenceEquals(source, latest) || !(candidateProcessIds ??= []).Add(processId))
                    continue;
            }

            GameProcessSnapshot? process = null;
            if (source.ProcessId is { } pid)
            {
                processesById ??= processes.ToDictionary(candidate => candidate.ProcessId);
                processesById.TryGetValue(pid, out process);
            }
            var key = new ObservationKey(source.ApplicationId, source.ProcessId, RpcOnly: true,
                process?.StartedAt?.UtcTicks,
                process?.StartedAt is null && source.ProcessId is > 0 ? processScanVersion : null);
            var state = GetOrCreateState(key, source.StartedAt ?? ValidStart(process?.StartedAt, now), seen);
            if (process?.IsForeground == true) state.LastForeground = now;
            candidates.Add(new Candidate(new GameActivitySnapshot(source.ApplicationId, ResolveRpcName(source, process),
                    source.StartedAt ?? state.StartedAt,
                    source.Details, source.State, ProcessId: source.ProcessId, Source: GameActivitySource.Rpc),
                process?.IsForeground == true, state.LastForeground, source.UpdatedAt));
        }

        foreach (var stale in _observations.Keys.Where(key => !seen.Contains(key)).ToArray())
            _observations.Remove(stale);

        var runningGames = recognized.GroupBy(game => game.Id, StringComparer.Ordinal)
            .Select(group => new RunningGameSnapshot(group.Key, group.First().Name,
                Array.AsReadOnly([.. group.Select(game => game.Process).OrderBy(process => process.ProcessId)]))
            {
                OverlayEnabledByDefault = group.All(game => game.OverlayDefault)
            })
            .OrderBy(game => game.ApplicationId, StringComparer.Ordinal).ToArray();
        var selected = candidates.MaxBy(candidate =>
            (candidate.Foreground, candidate.LastForeground, candidate.Updated))?.Activity;
        return new GameActivitySelectionResult(selected, Array.AsReadOnly(runningGames));
    }

    private static Dictionary<int, RpcActivity>? GetLatestRpcByProcess(IReadOnlyCollection<RpcActivity> rpc)
    {
        Dictionary<int, RpcActivity>? latestByProcess = null;
        foreach (var activity in rpc)
        {
            if (activity.ProcessId is not { } processId) continue;
            latestByProcess ??= [];
            if (!latestByProcess.TryGetValue(processId, out var latest) || activity.UpdatedAt > latest.UpdatedAt)
                latestByProcess[processId] = activity;
        }

        return latestByProcess;
    }

    private ObservationState GetOrCreateState(ObservationKey key, DateTimeOffset start,
        HashSet<ObservationKey> seen)
    {
        seen.Add(key);
        if (_observations.TryGetValue(key, out var state)) return state;

        state = new ObservationState(start);
        _observations.Add(key, state);
        return state;
    }

    private static string ResolveRpcName(RpcActivity activity, GameProcessSnapshot? process)
    {
        if (!string.IsNullOrWhiteSpace(activity.Name)) return activity.Name.Trim();
        var name = Path.GetFileNameWithoutExtension(process?.ExecutableName);
        return !string.IsNullOrWhiteSpace(name) ? name[..Math.Min(name.Length, 128)] : $"Игра {activity.ApplicationId}";
    }

    private static DateTimeOffset ValidStart(DateTimeOffset? value, DateTimeOffset now)
    {
        return value is { } start && start <= now.AddMinutes(1) && start > now.AddYears(-1) ? start : now;
    }

    private sealed record Candidate(
        GameActivitySnapshot Activity,
        bool Foreground,
        DateTimeOffset LastForeground,
        DateTimeOffset Updated);

    /// <summary>Identifies one recognized process or RPC-only observation across scans.</summary>
    private readonly record struct ObservationKey(
        string ApplicationId,
        int? ProcessId,
        bool RpcOnly,
        long? KernelCreationTicks,
        long? ProcessScanVersion);

    /// <summary>Retains the chosen start time and most recent foreground observation for one game identity.</summary>
    private sealed class ObservationState(DateTimeOffset startedAt)
    {
        public DateTimeOffset StartedAt { get; set; } = startedAt;
        public DateTimeOffset LastForeground { get; set; }
    }
}

internal sealed record GameActivitySelectionResult(
    GameActivitySnapshot? Activity,
    IReadOnlyList<RunningGameSnapshot> RunningGames);
