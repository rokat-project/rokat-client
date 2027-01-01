using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Realtime;

/// <summary>Subscribes one current profile inbox to personal wake-ups and transfer signaling.</summary>
public sealed class SignalRDirectMessageClient : IAsyncDisposable
{
    private readonly HttpMessageInvoker _webSocketHttp = new(ServerHttpTransport.CreateHandler());
    private readonly HubConnection _hub;
    private readonly string _sessionToken;
    private int _watchEstablished;

    public SignalRDirectMessageClient(ServerContext context)
    {
        var token = _sessionToken = context.SessionToken ??
            throw new ArgumentException("A current profile session is required.", nameof(context));
        ClientWebSocket? activeWebSocket = null;
        _hub = ProfileHubConnection.Create(context.ServerAddress, DirectMessageLimits.DirectMessagesHubPath,
            token, _webSocketHttp, socket => Volatile.Write(ref activeWebSocket, socket));
        _hub.Closed += exception =>
        {
            var watchWasEstablished = Interlocked.Exchange(ref _watchEstablished, 0) == 1;
            if (watchWasEstablished)
            {
                var reason = exception is null
                    ? Volatile.Read(ref activeWebSocket)?.CloseStatus?.ToString() ?? "NoException"
                    : ClientOperationalDiagnostics.ConnectionFailureReason(exception);
                ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeDisconnected,
                    "DirectMessagesHub", reason);
                if (exception is not null && exception is not OperationCanceledException)
                    ClientFailureDiagnostics.Record(exception, "DirectMessage.ConnectionClosed",
                        stage: "ClosedAfterWatch", failureCode: reason);
            }

            Changed?.Invoke();
            return Task.CompletedTask;
        };
        _hub.On<DirectMessagesChangedNotice>("DirectMessagesChanged", notice =>
        {
            if (notice.BlockPeerId is { } peer && peer != Guid.Empty) BlockChanged?.Invoke(peer);
            Changed?.Invoke();
        });
        _hub.On<DirectMessageSignalNotice>("DirectMessageSignal", value => Signal?.Invoke(value));
        _hub.On<DirectInvitationNotice>("DirectInvitationChanged", value => InvitationChanged?.Invoke(value));
        _hub.On<DeviceSyncFrame>("DeviceSync", value => DeviceSync?.Invoke(value));
    }

    public bool IsConnected => _hub.State == HubConnectionState.Connected;
    public event Action? Changed;
    public event Action<Guid>? BlockChanged;
    public event Action<DirectMessageSignalNotice>? Signal;
    public event Action<DirectInvitationNotice>? InvitationChanged;
    public event Action<DeviceSyncFrame>? DeviceSync;

    /// <summary>Checks whether this watcher was authenticated with the current profile credential.</summary>
    public bool UsesSessionToken(string? accessToken) => string.Equals(_sessionToken, accessToken, StringComparison.Ordinal);

    public async Task<DirectMessageInboxDto> StartAsync(Guid inboxId, CancellationToken token)
    {
        var stage = "DirectMessagesHubConnect";
        try
        {
            await _hub.StartAsync(token).ConfigureAwait(false);
            stage = "WatchDirectMessages";
            var inbox = await _hub.InvokeAsync<DirectMessageInboxDto>("WatchDirectMessages",
                new WatchDirectMessagesRequest(inboxId), token).ConfigureAwait(false);
            if (_hub.State != HubConnectionState.Connected)
                throw new AppApiException(AppApiError.Unreachable);
            Interlocked.Exchange(ref _watchEstablished, 1);
            ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery, stage, "Ready");
            return inbox;
        }
        catch (Exception exception)
        {
            var failure = exception is HubException hubError
                ? SignalRCommandErrors.ToApplicationException(hubError)
                : exception as AppApiException;
            var status = exception is HttpRequestException { StatusCode: { } httpStatus }
                ? (int)httpStatus
                : failure?.StatusCode;
            ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery, stage,
                ClientOperationalDiagnostics.ConnectionFailureReason(failure ?? exception), status,
                failure?.RequestId);
            throw;
        }
    }

    public Task<bool> RelayAsync(RelayDirectMessageSignalRequest request, CancellationToken token) =>
        InvokeAsync("RelayDirectMessageSignal", request, token);

    public Task<bool> RenewPeerLeaseAsync(DirectMessagePeerLeaseRequest request, CancellationToken token) =>
        InvokeAsync("RenewDirectMessagePeerLease", request, token);

    public Task<DirectInvitationNotice> ReadInvitationAsync(DirectInvitationRequest request, CancellationToken token) =>
        _hub.InvokeAsync<DirectInvitationNotice>("ReadDirectInvitation", request, token);

    public Task<bool> RelayDeviceSyncAsync(DeviceSyncFrame frame, CancellationToken token) =>
        _hub.InvokeAsync<bool>("RelayDeviceSync", frame, token);

    private async Task<bool> InvokeAsync(string method, object request, CancellationToken token)
    {
        try
        {
            return await _hub.InvokeAsync<bool>(method, request, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (HubException exception)
        {
            var applicationError = SignalRCommandErrors.ToApplicationException(exception);
            if (_hub.State == HubConnectionState.Connected &&
                applicationError.ServerCode is null or ApiErrorCodes.InternalError)
                ClientFailureDiagnostics.Record(exception, "DirectMessage.Command", ClientFailureLevel.Error,
                    stage: method, diagnosticSourceException: exception);
            throw;
        }
        catch (Exception exception)
        {
            if (exception is not (IOException or InvalidOperationException or OperationCanceledException or
                TimeoutException or WebSocketException))
                ClientFailureDiagnostics.Record(exception, "DirectMessage.Command", ClientFailureLevel.Error,
                    stage: method);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _watchEstablished, 0);
        await _hub.DisposeAsync().ConfigureAwait(false);
        _webSocketHttp.Dispose();
    }
}
