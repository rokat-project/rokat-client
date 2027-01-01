using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Realtime;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Schedules authenticated history traffic behind live signaling and normal inbox delivery.</summary>
internal sealed partial class DirectMessageInbox
{
    internal const int HistoryFrameCapacity = 16;
    internal const int HistoryPumpBatchSize = 4;

    private readonly Channel<DeviceSyncFrame> _historyFrames = CreateHistoryFrameQueue();
    private readonly Dictionary<Guid, DirectMessageDeviceDto> _historyPeers = [];
    private volatile HistorySyncStatus _historyStatus = new(HistorySyncStage.Waiting);
    private HistoryExchange? _history;
    private HistoryDeliveryCheckpoint _historyDelivery = new();
    private int _historyRequested;
    private long _historySendAfter;
    private long _historyPump = long.MaxValue;
    private long _historyDeadline = long.MaxValue;
    private long _historyRetry = long.MaxValue;

    internal HistorySyncStatus HistoryStatus => _historyStatus;

    internal static Channel<DeviceSyncFrame> CreateHistoryFrameQueue() =>
        Channel.CreateBounded<DeviceSyncFrame>(new BoundedChannelOptions(HistoryFrameCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });

    internal static int HistorySendIntervalMilliseconds(bool callActive) => callActive ? 300 : 40;

    internal void RequestHistorySync()
    {
        Interlocked.Exchange(ref _historyRequested, 1);
        _wakeups.Writer.TryWrite(true);
    }

    private void OnDeviceSync(DeviceSyncFrame frame)
    {
        if (frame is not { Payload.Length: > 0 and <= DeviceSyncLimits.MaxPayloadCharacters } ||
            frame.RecipientInboxId != InboxId || frame.InboxId == InboxId || frame.TransferId == Guid.Empty) return;
        _historyFrames.Writer.TryWrite(frame);
        _wakeups.Writer.TryWrite(true);
    }

    private TimeSpan WorkerDelay(bool recovering)
    {
        if (_context?.SessionToken is null) return TimeSpan.FromSeconds(20);
        if (recovering || _hub is not { IsConnected: true })
            return TimeSpan.FromSeconds(recovering ? 1 : 20);
        var next = Math.Min(_nextDelivery, Math.Min(_historyPump, _historyDeadline));
        if (!_invitations.IsEmpty) next = Math.Min(next, _nextInvitationCheck);
        if (_history is null) next = Math.Min(next, _historyRetry);
        var delay = Math.Clamp(next - Environment.TickCount64, 10, 20_000);
        if (_signalRetryAt != default)
            delay = Math.Min(delay, Math.Max(10, (long)(_signalRetryAt - _deliveryClock.GetUtcNow()).TotalMilliseconds));
        return TimeSpan.FromMilliseconds(delay);
    }

    private void ReportHistory(HistorySyncStage stage, HistorySyncFailure reason = HistorySyncFailure.None)
    {
        var next = new HistorySyncStatus(stage, _history?.Peer.Name, _history?.Received ?? 0, _history?.Total ?? 0,
            reason);
        if (_historyStatus == next) return;
        _historyStatus = next;
        _changed();
    }

    private void ResetHistory()
    {
        _historyPeers.Clear();
        _historyDelivery = new HistoryDeliveryCheckpoint();
        _historyRetry = long.MaxValue;
        EndExchange();
        while (_historyFrames.Reader.TryRead(out _)) { }
        ReportHistory(HistorySyncStage.Waiting);
    }

    private void EndExchange()
    {
        _history?.Dispose();
        _history = null;
        _historyDeadline = _historyPump = long.MaxValue;
    }

    private void DeferHistory(HistorySyncFailure reason = HistorySyncFailure.None)
    {
        ReportHistory(reason == HistorySyncFailure.None ? HistorySyncStage.Waiting : HistorySyncStage.Failed, reason);
        EndExchange();
        _historyRetry = Environment.TickCount64 + Random.Shared.Next(12_000, 20_000);
    }

    private static async Task<bool> SendHistoryAsync(SignalRDirectMessageClient hub, DeviceSyncFrame frame,
        CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(TimeSpan.FromSeconds(5));
        return await hub.RelayDeviceSyncAsync(frame, attempt.Token).ConfigureAwait(false);
    }

    private async Task SynchronizeDevicesAsync(ServerContext context, CancellationToken token)
    {
        if (_hub is not { IsConnected: true } hub || !ReferenceEquals(_context, context)) return;
        try
        {
            if (_history is { } stalled && Environment.TickCount64 >= _historyDeadline)
            {
                await SendHistoryAsync(hub, stalled.Cancel(), token).ConfigureAwait(false);
                DeferHistory(HistorySyncFailure.Connection);
            }

            // Do a bounded amount of work while holding the inbox lock, never wait for a peer's response here.
            for (var index = 0; index < HistoryPumpBatchSize && _historyFrames.Reader.TryRead(out var frame); index++)
            {
                await HandleHistoryAsync(context, hub, frame, token).ConfigureAwait(false);
                if (_history is not { Finished: true }) continue;

                ReportHistory(HistorySyncStage.Completed);
                EndExchange();
            }
            if (_historyFrames.Reader.TryPeek(out _)) _wakeups.Writer.TryWrite(true);
            if (_history is null)
            {
                // Finish the current device list before a new request can restart it from the first peer.
                if (_historyPeers.Count == 0 &&
                    (Interlocked.Exchange(ref _historyRequested, 0) != 0 || Environment.TickCount64 >= _historyRetry))
                {
                    _historyRetry = long.MaxValue;
                    var directory = await ReadOwnDevicesAsync(context, token).ConfigureAwait(false);
                    foreach (var peer in directory.Devices.Where(item => item.InboxId != InboxId && item.IsOnline))
                        _historyPeers[peer.InboxId] = peer;
                    if (_historyPeers.Count == 0) DeferHistory();
                }

                if (_historyPeers.Count == 0) return;
                var source = _historyPeers.Values.First();
                _historyPeers.Remove(source.InboxId);
                _history = new HistoryExchange(context, InboxId, source);
                if (!await SendHistoryAsync(hub, _history.Request(context.ProfileIdentityKey), token).ConfigureAwait(false))
                {
                    DeferHistory();
                    if (_historyPeers.Count > 0) _wakeups.Writer.TryWrite(true);
                    return;
                }
                _historyDeadline = Environment.TickCount64 + 40_000;
                ReportHistory(HistorySyncStage.Transferring);
            }

            _historyPump = long.MaxValue;
            if (!_history.ReadyToSend) return;
            if (Environment.TickCount64 < _historySendAfter)
            {
                _historyPump = _historySendAfter;
                return;
            }

            if (_history.Next(_state) is not { } part) return;
            if (!await SendHistoryAsync(hub, part, token).ConfigureAwait(false))
            {
                DeferHistory(HistorySyncFailure.Connection);
                return;
            }
            _historySendAfter = Environment.TickCount64 +
                                HistorySendIntervalMilliseconds(IsCallActive?.Invoke() == true);
            _historyDeadline = Environment.TickCount64 + 40_000;
        }
        catch (Exception exception) when (!token.IsCancellationRequested && IsHistoryFailure(exception))
        {
            var reason = exception switch
            {
                CryptographicException or JsonException or FormatException or InvalidDataException or ArgumentException or
                    DirectMessageActionException => HistorySyncFailure.Verification,
                IOException or UnauthorizedAccessException => HistorySyncFailure.Storage,
                _ => HistorySyncFailure.Connection
            };
            var cancel = _history?.Cancel();
            DeferHistory(reason);
            if (cancel is not null && hub.IsConnected)
            {
                try { await SendHistoryAsync(hub, cancel, token).ConfigureAwait(false); }
                catch (Exception error) when (!token.IsCancellationRequested && IsHistoryFailure(error)) { }
            }
            if (_historyPeers.Count > 0) _wakeups.Writer.TryWrite(true);
        }
    }

    private static bool IsHistoryFailure(Exception exception) => exception is InvalidDataException or IOException or
        UnauthorizedAccessException or CryptographicException or FormatException or JsonException or ArgumentException or
        InvalidOperationException or DirectMessageActionException or OperationCanceledException or HubException or
        AppApiException or HttpRequestException or System.Net.WebSockets.WebSocketException;

    private async Task HandleHistoryAsync(ServerContext context, SignalRDirectMessageClient hub, DeviceSyncFrame frame,
        CancellationToken token)
    {
        if (frame.Kind == DeviceSyncKind.Request)
        {
            if (_history is not null)
            {
                await SendHistoryAsync(hub, new DeviceSyncFrame(InboxId, frame.InboxId, frame.TransferId,
                    DeviceSyncKind.Cancel, 0, "busy"), token).ConfigureAwait(false);
                return;
            }
            var directory = await ReadOwnDevicesAsync(context, token).ConfigureAwait(false);
            var peer = directory.Devices.SingleOrDefault(item => item.InboxId == frame.InboxId && item.IsOnline) ??
                       throw new CryptographicException();
            _historyPeers.Remove(peer.InboxId);
            _history = new HistoryExchange(context, InboxId, peer, frame.TransferId);
        }

        if (_history is not { } exchange || frame.TransferId != exchange.Id || frame.InboxId != exchange.Peer.InboxId)
            return;
        if (frame.Kind == DeviceSyncKind.Cancel)
        {
            DeferHistory();
            return;
        }

        DeviceSyncFrame? reply;
        if (frame.Kind is DeviceSyncKind.Request or DeviceSyncKind.Confirm)
        {
            reply = exchange.Establish(frame, context.ProfileIdentityKey);
            // The peer is registered now. Drain any pre-registration deliveries that missed this snapshot.
            if (_historyDelivery.ObserveDevice(exchange.Peer.InboxId, exchange.Peer.Generation, _state.Outbox))
                Wake();
        }
        else
            reply = await exchange.ReceiveAsync(frame, _state, PersistHistoryAsync, token).ConfigureAwait(false);
        if (reply is not null && !await SendHistoryAsync(hub, reply, token).ConfigureAwait(false))
        {
            DeferHistory(HistorySyncFailure.Connection);
            return;
        }

        _historyDeadline = Environment.TickCount64 + 40_000;
        ReportHistory(HistorySyncStage.Transferring);
    }

    private async Task PersistHistoryAsync(IReadOnlyList<HistoryChange> changes, CancellationToken token)
    {
        var merged = HistoryChange.Merge(_state, _instanceId, _profileId, changes);
        // Background convergence updates the view and counters without creating incoming notifications.
        if (ReferenceEquals(merged, _state)) return;
        var outboxChanged = !ReferenceEquals(merged.Outbox, _state.Outbox);
        await SaveAsync(merged, token).ConfigureAwait(false);
        if (outboxChanged && _historyDelivery.ConfirmMergedReceipts(merged.Outbox)) RequestHistorySync();
    }
}
