using Rokat.Client.Core.Connections;

namespace Rokat.Client.Application.DirectMessages;

public enum HistorySyncStage { Waiting, Transferring, Completed, Failed }

public enum HistorySyncFailure { None, Verification, Connection, Storage }

public sealed record HistorySyncStatus(HistorySyncStage Stage, string? Source = null, int Received = 0, int Total = 0,
    HistorySyncFailure Reason = HistorySyncFailure.None);

/// <summary>Exposes live profile synchronization for one authenticated server independently of other servers.</summary>
public sealed partial class DirectMessageService
{
    public void RequestHistorySync(ServerContext context)
    {
        if (_inboxes.TryGetValue((context.InstanceId, context.UserId), out var inbox))
            inbox.Value.RequestHistorySync();
    }

    public HistorySyncStatus GetHistorySyncStatus(ServerContext context) =>
        _inboxes.TryGetValue((context.InstanceId, context.UserId), out var inbox)
            ? inbox.Value.HistoryStatus
            : new HistorySyncStatus(HistorySyncStage.Waiting);
}
