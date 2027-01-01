using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Diagnostics;
using Rokat.Client.Transport.Http;
using Rokat.Contracts;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Realtime;

/// <summary>SignalR adapter for authenticated text commands and durable message events.</summary>
public sealed partial class SignalRTextRealtimeClient(
    ChatConfirmationMetrics? confirmationMetrics = null,
    NetworkTrafficMeter? trafficMeter = null) : ITextRealtimeClient
{
    private HubConnection? _connection;
    private HttpMessageInvoker? _webSocketHttp;
    private int _intentionalStop;
    private string? _lastRequestId;
    private TimeSpan? _lastRetryAfter;
    private bool _lastResponseRateLimited;
    private int? _lastStatusCode;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly Lock _activeCommandsGate = new();
    private readonly HashSet<Task> _activeCommands = [];
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(25);
    private volatile bool _credentialsReady;
    private volatile bool _sessionRevoked;

    public event Action? BotProposalsChanged;
    public event Func<BotInteractionChangedNotice, Task>? BotInteractionChanged;
    public event Func<ChannelEventDto, Task>? EventReceived;
    public event Func<TypingEvent, Task>? TypingReceived;
    public event Func<VoicePresenceChanged, Task>? VoicePresenceChanged;
    public event Func<ProfileChanged, Task>? ProfileChanged;
    public event Func<MemberPresenceChanged, Task>? MemberPresenceChanged;
    public event Func<QuickNotificationReceived, Task>? QuickNotificationReceived;
    public event Func<MemberModerationNotice, Task>? MemberModerationNoticeReceived;
    public event Func<GameActivityChanged, Task>? GameActivityChanged;
    public event Func<ServerInfoResponse, Task>? ServerInfoChanged;
    public event Func<ChannelParticipantChanged, Task>? ChannelParticipantChanged;
    public event Func<ServerMediaQualityDto, Task>? MediaQualityChanged;
    public event Func<AfkSettingsDto, Task>? AfkSettingsChanged;
    public event Func<ProfileSettingsChangedNotice, Task>? ProfileSettingsChanged;

    public Task<AfkStateResponse> ReportActivityAsync(ReportActivityRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<AfkStateResponse>("ReportActivity", cancellationToken, request);
    }

    public event Action<bool>? ConnectionStateChanged;
    public event Action<string?>? SessionRevoked;

    public async Task ConnectAsync(Uri serverAddress, string accessToken, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        ClientDiagnosticError? diagnosticError = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CommandTimeout);
        try
        {
            await _commandGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                await ConnectCoreAsync(serverAddress, accessToken, deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                _commandGate.Release();
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            diagnosticError = ClientDiagnosticError.Timeout;
            var translated = new AppApiException(AppApiError.Timeout);
            ClientFailureDiagnostics.Record(translated, "Realtime.Connect",
                stage: "ConnectTimeout", statusCode: _lastStatusCode, requestId: _lastRequestId,
                durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                diagnosticSourceException: exception);
            throw translated;
        }
        catch (AppApiException exception)
        {
            diagnosticError = AppApiDiagnostics.Classify(exception);
            throw;
        }
        catch (OperationCanceledException)
        {
            diagnosticError = ClientDiagnosticError.Cancelled;
            throw;
        }
        catch (Exception exception)
        {
            diagnosticError = ClientDiagnosticError.Unexpected;
            ClientFailureDiagnostics.Record(exception, "Realtime.Connect", ClientFailureLevel.Error,
                stage: "Connect", statusCode: _lastStatusCode, requestId: _lastRequestId,
                durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        finally
        {
            ClientOperationalDiagnostics.Record(new ClientOperationalDiagnostic(DateTimeOffset.UtcNow,
                ClientDiagnosticCategory.Realtime, ClientDiagnosticOperation.RealtimeConnect,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, _lastStatusCode, diagnosticError,
                DiagnosticRequestId.Normalize(_lastRequestId)));
        }
    }

    private async Task ConnectCoreAsync(Uri serverAddress, string accessToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serverAddress);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ArgumentException("Access token is required.", nameof(accessToken));
        await DisposeConnectionAsync().ConfigureAwait(false);
        _sessionRevoked = false;
        _webSocketHttp = new HttpMessageInvoker(ServerHttpTransport.CreateHandler(serverAddress));
        var webSocketHttp = _webSocketHttp;
        var hubUri = new Uri(serverAddress, ProtocolConstants.AppHubPath);
        ClientWebSocket? activeWebSocket = null;
        var builder = new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
                options.HttpMessageHandlerFactory = inner =>
                {
                    inner.Dispose();
                    return new RequestIdHandler(ServerHttpTransport.CreateHandler(serverAddress), response =>
                    {
                        _lastRequestId = response.Headers.TryGetValues("X-Request-Id", out var values)
                            ? values.FirstOrDefault()
                            : null;
                        _lastStatusCode = (int)response.StatusCode;
                        _lastResponseRateLimited = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests;
                        _lastRetryAfter = HttpRetryAfter.Read(response);
                    });
                };
                options.WebSocketFactory = async (context, token) =>
                {
                    var socket = new ClientWebSocket();
                    socket.Options.CollectHttpResponseDetails = true;
                    try
                    {
                        socket.Options.SetRequestHeader("Authorization", $"Bearer {accessToken}");
                        await socket.ConnectAsync(context.Uri, webSocketHttp, token).ConfigureAwait(false);
                        Volatile.Write(ref activeWebSocket, socket);
                        return socket;
                    }
                    catch (Exception exception)
                    {
                        var status = (int)socket.HttpStatusCode;
                        if (status is >= 400 and <= 599) _lastStatusCode = status;
                        socket.Dispose();
                        if (!token.IsCancellationRequested)
                            ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery,
                                "AppHubWebSocketUpgrade",
                                ClientOperationalDiagnostics.ConnectionFailureReason(exception),
                                status is >= 100 and <= 599 ? status : null, _lastRequestId);
                        throw;
                    }
                };
            });
        if (trafficMeter is null)
            builder.AddJsonProtocol(options =>
                options.PayloadSerializerOptions.TypeInfoResolver = Generated.AppApiJsonContext.Default);
        else
            builder.Services.AddSingleton<IHubProtocol>(new CountingHubProtocol(serverAddress, trafficMeter));
        var connection = builder.Build();
        _connection = connection;
        InitializeAutoModEvents(connection);
        // The context coordinator owns reconnect and replay. Session shutdown and
        // disposal must not announce an unrelated transport failure.
        connection.Closed += exception =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _connection), connection) || _sessionRevoked ||
                Volatile.Read(ref _intentionalStop) != 0) return Task.CompletedTask;

            _credentialsReady = false;
            var reason = exception is null
                ? Volatile.Read(ref activeWebSocket)?.CloseStatus?.ToString() ?? "NoException"
                : ClientOperationalDiagnostics.ConnectionFailureReason(exception);
            ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeDisconnected,
                "AppHub", reason, _lastStatusCode, _lastRequestId);
            if (exception is not null)
                ClientFailureDiagnostics.Record(exception, "Realtime.ConnectionClosed",
                    stage: "Closed", statusCode: _lastStatusCode,
                    requestId: _lastRequestId, failureCode: reason);
            ConnectionStateChanged?.Invoke(false);
            return Task.CompletedTask;
        };
        _connection.On<MessageEdited>("MessageEdited", message => PublishEventAsync(new ChannelEventDto(message.EventId,
            message.ScopeId, message.ScopeSequence, ChannelEventType.MessageEdited, message.Message)));
        _connection.On<MessageDeleted>("MessageDeleted", message => PublishEventAsync(new ChannelEventDto(
            message.EventId,
            message.ScopeId, message.ScopeSequence, ChannelEventType.MessageDeleted, message.Message)));
        _connection.On<ChannelEventDto>("ChannelEvent", PublishEventAsync);
        _connection.On(nameof(BotProposalsChanged), () =>
        {
            if (ReferenceEquals(connection, _connection)) BotProposalsChanged?.Invoke();
        });
        _connection.On<BotInteractionChangedNotice>("BotInteractionChanged",
            notice => PublishAsync(BotInteractionChanged, notice));
        _connection.On<AfkSettingsDto>("AfkSettingsChanged", notice => PublishAsync(AfkSettingsChanged, notice));
        _connection.On<ProfileSettingsChangedNotice>("ProfileSettingsChanged",
            notice => notice is not null ? PublishAsync(ProfileSettingsChanged, notice) : Task.CompletedTask);
        _connection.On<ServerMediaQualityDto>("MediaQualityChanged",
            notice => PublishAsync(MediaQualityChanged, notice));
        _connection.On<ChannelParticipantsChanged>("ChannelParticipantsChanged", async notice =>
        {
            foreach (var participant in notice.Participants)
                await PublishAsync(ChannelParticipantChanged,
                        new ChannelParticipantChanged(notice.ChannelId, participant))
                    .ConfigureAwait(false);
        });
        _connection.On<TypingEvent>("Typing", PublishTypingAsync);
        _connection.On<VoicePresenceChanged?>("VoicePresenceChanged",
            notice => notice?.Snapshot is { } snapshot && notice.ChannelId == snapshot.ChannelId &&
                      notice.RoomId == snapshot.RoomId && HttpAppApi.IsVoicePresenceChannelValid(snapshot)
                ? PublishAsync(VoicePresenceChanged, notice)
                : Task.CompletedTask);
        connection.On<SessionRevokedNotice?>("SessionRevoked", notice =>
            ReferenceEquals(Volatile.Read(ref _connection), connection)
                ? HandleSessionRevokedAsync(notice?.Reason)
                : Task.CompletedTask);
        _connection.On<ProfileChanged>("ProfileChanged", notice => PublishAsync(ProfileChanged, notice));
        _connection.On<MemberPresenceChanged>("MemberPresenceChanged",
            notice => PublishAsync(MemberPresenceChanged, notice));
        _connection.On<QuickNotificationReceived>("QuickNotificationReceived",
            notice => notice is not null ? PublishAsync(QuickNotificationReceived, notice) : Task.CompletedTask);
        connection.On<MemberModerationNotice>(nameof(MemberModerationNoticeReceived), notice =>
            notice is not null && ReferenceEquals(Volatile.Read(ref _connection), connection)
                ? PublishAsync(MemberModerationNoticeReceived, notice)
                : Task.CompletedTask);
        _connection.On<GameActivityChanged>("GameActivityChanged", notice => PublishAsync(GameActivityChanged, notice));
        _connection.On<ServerInfoResponse>("ServerInfoChanged", notice => PublishAsync(ServerInfoChanged, notice));
        await StartConnectionSafeAsync(connection, cancellationToken).ConfigureAwait(false);
        if (_sessionRevoked) throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionRevoked);
        if (connection.State != HubConnectionState.Connected)
            throw new AppApiException(AppApiError.Unreachable, requestId: _lastRequestId);
        _credentialsReady = true;
        ConnectionStateChanged?.Invoke(true);
    }

    public Task<SubscriptionResult> SubscribeChannelAsync(SubscribeChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<SubscriptionResult>("SubscribeChannel", cancellationToken, request);
    }

    public Task<IReadOnlyList<SubscriptionResult>> SubscribeChannelsAsync(IReadOnlyList<SubscribeChannelRequest> requests,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<IReadOnlyList<SubscriptionResult>>("SubscribeChannels", cancellationToken,
            (object)requests.ToArray());
    }

    public Task UnsubscribeChannelAsync(UnsubscribeChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<SubscriptionResult>("UnsubscribeChannel", cancellationToken, request);
    }

    public async Task<SendMessageResult> SendMessageAsync(SendMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = confirmationMetrics?.StartAttempt() ?? 0;
        try
        {
            var result = await InvokeAsync<SendMessageResult>("SendMessage", cancellationToken, request)
                .ConfigureAwait(false);
            TextResponseValidator.ValidateSendResult(result, request);
            confirmationMetrics?.RecordConfirmed(started);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            confirmationMetrics?.RecordCancelled();
            throw;
        }
        catch
        {
            confirmationMetrics?.RecordFailed();
            throw;
        }
    }

    public async Task<MessageDto> EditMessageAsync(EditMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        return (await InvokeAsync<EditMessageResult>("EditMessage", cancellationToken, request).ConfigureAwait(false))
            .Message;
    }

    public async Task<MessageDto> DeleteMessageAsync(DeleteMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        return (await InvokeAsync<DeleteMessageResult>("DeleteMessage", cancellationToken, request)
                .ConfigureAwait(false))
            .Message;
    }

    public Task<ReactionMutationResult> AddReactionAsync(Guid channelId, Guid messageId, ReactionRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<ReactionMutationResult>(ProtocolConstants.AddReactionMethod, cancellationToken, channelId,
            messageId, request);
    }

    public Task<ReactionMutationResult> RemoveReactionAsync(Guid channelId, Guid messageId, ReactionRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<ReactionMutationResult>(ProtocolConstants.RemoveReactionMethod, cancellationToken, channelId,
            messageId, request);
    }


    public Task SendTypingAsync(TypingRequest request, CancellationToken cancellationToken = default)
    {
        // The hub returns the event even though the sender does not consume its payload.
        return InvokeAsync<TypingEvent>("Typing", cancellationToken, request);
    }

    public Task SendQuickNotificationAsync(QuickNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync("SendQuickNotification", cancellationToken, request);
    }

    public Task SetGameActivityAsync(UpdateGameActivityRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync(ProtocolConstants.SetGameActivityMethod, cancellationToken, request);
    }

    public Task HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAsync("Heartbeat", cancellationToken, request);
    }

    public Task<IReadOnlyList<ChannelHeartbeatStatus>> HeartbeatChannelsAsync(IReadOnlyList<Guid> channelIds,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<IReadOnlyList<ChannelHeartbeatStatus>>("HeartbeatChannels", cancellationToken,
            channelIds.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        await _commandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task InvokeAsync(string method, CancellationToken cancellationToken, params object?[] args)
    {
        await InvokeAsync<object?>(method, cancellationToken, args).ConfigureAwait(false);
    }

    private async Task<T> InvokeAsync<T>(string method, CancellationToken cancellationToken, params object?[] args)
    {
        var started = Stopwatch.GetTimestamp();
        ClientDiagnosticError? diagnosticError = null;
        string? serverError = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CommandTimeout);
        Task<T>? invocation = null;
        try
        {
            await _commandGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                // Cancellation of the caller can precede propagation to the linked deadline.
                // A command queued on the old session must not enter a newly connected hub.
                cancellationToken.ThrowIfCancellationRequested();
                if (!_credentialsReady || _connection is not { State: HubConnectionState.Connected } connection)
                    throw new AppApiException(AppApiError.Unreachable);
                invocation = InvokeCoreAsync<T>(connection, method, args, deadline.Token);
                lock (_activeCommandsGate)
                {
                    _activeCommands.Add(invocation);
                }
            }
            finally
            {
                // Admission is serialized with credential rotation; independent commands may await their replies together.
                _commandGate.Release();
            }

            return await invocation.ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            diagnosticError = ClientDiagnosticError.Timeout;
            var translated = new AppApiException(AppApiError.Timeout);
            ClientFailureDiagnostics.Record(translated, "Realtime.Command",
                stage: method, durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                diagnosticSourceException: exception);
            throw translated;
        }
        catch (AppApiException exception)
        {
            diagnosticError = AppApiDiagnostics.Classify(exception);
            if (ApiErrorCodes.IsKnown(exception.ServerCode)) serverError = exception.ServerCode;
            throw;
        }
        catch (OperationCanceledException)
        {
            diagnosticError = ClientDiagnosticError.Cancelled;
            throw;
        }
        catch (Exception exception)
        {
            diagnosticError = ClientDiagnosticError.Unexpected;
            ClientFailureDiagnostics.Record(exception, "Realtime.Command", ClientFailureLevel.Error,
                stage: method, durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                failureCode: serverError);
            throw;
        }
        finally
        {
            int? pending = null;
            if (invocation is not null)
                lock (_activeCommandsGate)
                {
                    _activeCommands.Remove(invocation);
                    pending = _activeCommands.Count;
                }
            var isSend = method == "SendMessage";
            ClientOperationalDiagnostics.Record(new ClientOperationalDiagnostic(DateTimeOffset.UtcNow,
                isSend ? ClientDiagnosticCategory.Chat : ClientDiagnosticCategory.Realtime,
                isSend ? ClientDiagnosticOperation.ChatSend : ClientDiagnosticOperation.RealtimeCommand,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, Error: diagnosticError, ServerError: serverError,
                Pending: pending));
        }
    }

    private static async Task<T> InvokeCoreAsync<T>(HubConnection connection, string method,
        object?[] args, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.InvokeCoreAsync<T>(method, args, cancellationToken).ConfigureAwait(false);
        }
        catch (HubException exception)
        {
            throw SignalRCommandErrors.ToApplicationException(exception);
        }
    }

    private Task PublishEventAsync(ChannelEventDto @event)
    {
        return PublishAsync(EventReceived, @event);
    }

    private static async Task PublishAsync<T>(Func<T, Task>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            await handler(value).ConfigureAwait(false);
    }

    private async Task StartConnectionSafeAsync(HubConnection connection, CancellationToken cancellationToken)
    {
        _lastRequestId = null;
        _lastRetryAfter = null;
        _lastResponseRateLimited = false;
        _lastStatusCode = null;
        try
        {
            await connection.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppApiException(AppApiError.Timeout, requestId: _lastRequestId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception) when (_lastResponseRateLimited)
        {
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.RateLimited, _lastRequestId, 429,
                _lastRetryAfter ?? TimeSpan.FromSeconds(1));
        }
        catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.RateLimited, _lastRequestId, 429,
                TimeSpan.FromSeconds(1));
        }
        catch (Exception exception)
        {
            var status = exception is HttpRequestException { StatusCode: { } httpStatus }
                ? (int)httpStatus
                : _lastStatusCode;
            // SignalR aggregates failures when none of its transports can start.
            var isTransportFailure = exception is HttpRequestException or IOException or WebSocketException
                or AggregateException;
            var code = isTransportFailure && status is not (401 or 403)
                ? AppApiError.Unreachable
                : AppApiError.RequestFailed;
            var translated = new AppApiException(code, requestId: _lastRequestId, statusCode: status);
            ClientFailureDiagnostics.Record(translated, "Realtime.Start", ClientFailureLevel.Error,
                stage: status is >= 400 ? "Negotiate" : "Start", statusCode: status, requestId: _lastRequestId,
                failureCode: ClientOperationalDiagnostics.ConnectionFailureReason(exception),
                diagnosticSourceException: exception);
            throw translated;
        }
    }

    private Task PublishTypingAsync(TypingEvent @event)
    {
        return PublishAsync(TypingReceived, @event);
    }

    private async Task HandleSessionRevokedAsync(string? reason)
    {
        _sessionRevoked = true;
        _credentialsReady = false;
        SessionRevoked?.Invoke(reason);
        var connection = _connection;
        if (connection is null) return;
        Interlocked.Increment(ref _intentionalStop);
        try
        {
            await connection.StopAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            // A concurrent disconnect can make StopAsync observe an already closed hub.
            Trace.WriteLine($"SignalR session was already stopped: {exception.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _intentionalStop);
        }
    }

    private async Task DisposeConnectionAsync()
    {
        _credentialsReady = false;
        var webSocketHttp = _webSocketHttp;
        _webSocketHttp = null;
        if (_connection is null)
        {
            webSocketHttp?.Dispose();
            return;
        }

        var connection = _connection;
        _connection = null;
        Interlocked.Increment(ref _intentionalStop);
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            webSocketHttp?.Dispose();
            Interlocked.Decrement(ref _intentionalStop);
        }
    }

    /// <summary>Captures an opaque HTTP correlation identifier without retaining response bodies or authorization headers.</summary>
    private sealed class RequestIdHandler(HttpMessageHandler inner, Action<HttpResponseMessage> received)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            received(response);
            return response;
        }
    }

    /// <summary>Payload sent by the server when an authenticated session is revoked.</summary>
    internal sealed record SessionRevokedNotice(string? Reason);
}
