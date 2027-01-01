namespace Rokat.Client.Application.Network;

public enum NetworkCopyState
{
    Unknown, Unavailable, Pending, Current, Deleted, NeedsCode, QuotaExceeded, Conflict, Failed, Paused
}

/// <summary>Public status of one recovery location. Contains no session tokens, recovery or account keys.</summary>
public sealed record NetworkCopyStatus(Guid InstanceId, string Name, Uri Address, NetworkCopyState State,
    DateTimeOffset? LastSuccess, int RetentionDays, bool ResetPending, bool WithdrawalPending,
    bool HasCopy, bool Available, bool ContributionFailed = false, bool ProfilesEnabled = true);

/// <summary>Summary for devices and synchronization settings. Recovery secrets require an explicit action.</summary>
public sealed record NetworkStatus(bool SyncEnabled, bool Participating, bool CanShowCode,
    IReadOnlyList<NetworkCopyStatus> Copies, bool HasSyncKey = false)
{
    public static NetworkStatus Initial { get; } = new(true, true, false, []);
    public bool CodeReminder { get; init; }
    public int CurrentCount => Copies.Count(copy => copy.State == NetworkCopyState.Current);
    public int AvailableCount => Copies.Count(copy => copy.Available);
    public bool AvailabilityUnknown => Copies.Any(copy => copy.State == NetworkCopyState.Unknown ||
        copy is
        {
            HasCopy: true, Available: false, State: NetworkCopyState.Paused or NetworkCopyState.Failed
            or NetworkCopyState.Conflict or NetworkCopyState.QuotaExceeded
        });
    public bool RequiresAttention => ResetPending || SyncEnabled &&
        Copies.Any(copy => copy.State is NetworkCopyState.NeedsCode or NetworkCopyState.Conflict);
    public bool ResetPending => Copies.Any(copy => copy.ResetPending);
    public bool WithdrawalPending => Copies.Any(copy => copy.WithdrawalPending);
}

public enum NetworkAction
{
    EnableSync, DisableSync, EnableRecommendations, DisableRecommendations,
    ResetCode, Retry, DeleteCopy, ResumeCopy, UnlockCopy, ExportZip
}
