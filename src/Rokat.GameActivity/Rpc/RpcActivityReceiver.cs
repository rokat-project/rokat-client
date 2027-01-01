using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Rokat.GameActivity.Rpc;

/// <summary>Receives the bounded activity subset of Discord RPC on a free local IPC endpoint and loopback TCP port.</summary>
internal sealed class RpcActivityReceiver(GameActivityOptions options, Action<string, RpcActivity?> publish)
    : IAsyncDisposable
{
    private static readonly byte[] ReadyPayload =
        [.. """
        {"cmd":"DISPATCH","evt":"READY","nonce":null,"data":{
          "v":1,"config":{"cdn_host":"","api_endpoint":"","environment":"production"},
          "user":{"id":"0","username":"Rokat","discriminator":"0","global_name":"Rokat",
                  "avatar":null,"bot":false,"flags":0,"premium_type":0}}}
        """u8];

    private static readonly HashSet<string> AllowedOrigins =
        ["https://discord.com", "https://ptb.discord.com", "https://canary.discord.com"];

    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<Guid, Task> _connections = [];
    private readonly SemaphoreSlim _slots = new(options.MaxConnections, options.MaxConnections);
    private readonly List<Task> _listeners = [];
    private readonly RpcActivityCommandHandler _commands = new(publish);
    private TcpListener? _tcp;
    private Socket? _unix;
    private string? _unixPath;
    private CancellationTokenRegistration _linkedCancellation;

    public void Start(CancellationToken cancellationToken)
    {
        _linkedCancellation = cancellationToken.Register(() => _shutdown.Cancel());
        if (options.EnableIpc)
        {
            if (OperatingSystem.IsWindows()) StartWindowsPipe();
            else StartUnixSocket();
        }

        if (options is { EnableWebSocket: false, EnableHttp: false }) return;

        for (var port = options.FirstTcpPort; port <= options.LastTcpPort; port++)
        {
            var candidate = new TcpListener(IPAddress.Loopback, port);
            try
            {
                candidate.Server.ExclusiveAddressUse = true;
                candidate.Start(options.MaxConnections);
                _tcp = candidate;
                _listeners.Add(Task.Run(() => AcceptTcpAsync(_shutdown.Token), CancellationToken.None));
                break;
            }
            catch (SocketException)
            {
                candidate.Stop();
            }
        }
    }

    private void StartWindowsPipe()
    {
        for (var index = 0; index < 10; index++)
        {
            var name = $"discord-ipc-{index}";
            try
            {
                var first = CreatePipe(name, true);
                _listeners.Add(Task.Run(() => AcceptPipesAsync(name, first, _shutdown.Token)));
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static NamedPipeServerStream CreatePipe(string name, bool first)
    {
        return new NamedPipeServerStream(name, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly |
            (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 8192, 8192);
    }

    private void StartUnixSocket()
    {
        var directory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
        for (var index = 0; index < 10; index++)
        {
            var path = Path.Combine(directory, $"discord-ipc-{index}");
            if (File.Exists(path)) continue;
            var candidate = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                candidate.Bind(new UnixDomainSocketEndPoint(path));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                candidate.Listen(options.MaxConnections);
                _unix = candidate;
                _unixPath = path;
                _listeners.Add(Task.Run(() => AcceptUnixAsync(_shutdown.Token)));
                break;
            }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
            {
                candidate.Dispose();
            }
        }
    }

    private async Task AcceptPipesAsync(string name, NamedPipeServerStream first, CancellationToken cancellationToken)
    {
        var pending = first;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                pending ??= CreatePipe(name, false);
                await pending.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var accepted = pending;
                pending = null;
                RunConnection(accepted, stream => HandleIpcAsync(stream, cancellationToken));
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
        }
        finally
        {
            if (pending is not null) await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task AcceptUnixAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _unix!.AcceptAsync(cancellationToken).ConfigureAwait(false);
                RunConnection(new NetworkStream(client, true),
                    stream => HandleIpcAsync(stream, cancellationToken));
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
        }
    }

    private async Task AcceptTcpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _tcp!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                client.NoDelay = true;
                RunConnection(client.GetStream(), stream => HandleHttpAsync(stream, cancellationToken));
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
        }
    }

    private void RunConnection(Stream stream, Func<Stream, Task> handler)
    {
        if (!_slots.Wait(0))
        {
            stream.Dispose();
            return;
        }

        var id = Guid.NewGuid();
        var task = Task.Run(async () =>
        {
            await using (stream.ConfigureAwait(false))
            {
                try
                {
                    await handler(stream).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransportFailure(ex))
                {
                }
                finally
                {
                    _slots.Release();
                }
            }
        });
        _connections[id] = task;
        _ = task.ContinueWith(completed => _connections.TryRemove(id, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal async Task HandleIpcAsync(Stream stream, CancellationToken cancellationToken)
    {
        var key = Guid.NewGuid().ToString("N");
        var applicationId = "";
        var handshook = false;
        var header = new byte[8];
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await using var messages = CreateMessageLimiter();
            while (!cancellationToken.IsCancellationRequested)
            {
                var token = handshook ? cancellationToken : handshakeTimeout.Token;
                await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                var opcode = BinaryPrimitives.ReadInt32LittleEndian(header);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                if (length < 0 || length > options.MaxPayloadBytes || !AcceptRate(messages)) return;
                var bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                switch (opcode)
                {
                    case 2:
                        return;
                    case 3:
                        {
                            await WriteIpcAsync(stream, 4, bytes, token).ConfigureAwait(false);
                            continue;
                        }
                    case 4:
                        continue;
                }
                using var message = Parse(bytes);
                if (!handshook)
                {
                    if (opcode != 0 || !Handshake(message.RootElement, out applicationId)) return;
                    handshook = true;
                    await WriteIpcAsync(stream, 1, ReadyPayload, token).ConfigureAwait(false);
                }
                else
                {
                    if (opcode != 1) return;
                    var response = _commands.Handle(key, applicationId, message.RootElement);
                    await WriteIpcAsync(stream, 1, Serialize(response), token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            publish(key, null);
        }
    }

    private static async Task WriteIpcAsync(Stream stream, int opcode, byte[] payload,
        CancellationToken cancellationToken)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleHttpAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var request = await RpcHttpProtocol.ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
        if (request is null) return;
        var headers = request.Value.Headers;
        if (!headers.TryGetValue("Host", out var host) || !RpcHttpProtocol.IsLoopbackHost(host) ||
            (headers.TryGetValue("Origin", out var origin) && !AllowedOrigins.Contains(origin)))
        {
            await RpcHttpProtocol.WriteResponseAsync(stream, 403, "Forbidden", "{}", timeout.Token)
                .ConfigureAwait(false);
            return;
        }

        if (!Uri.TryCreate("http://127.0.0.1" + request.Value.Target, UriKind.Absolute, out var uri)) return;
        var query = RpcHttpProtocol.ParseQuery(uri.Query);
        query.TryGetValue("client_id", out var applicationId);
        if (query.GetValueOrDefault("v", "1") != "1" || query.GetValueOrDefault("encoding", "json") != "json" ||
            !ValidApplicationId(applicationId))
        {
            await RpcHttpProtocol.WriteResponseAsync(stream, 400, "Bad Request", "{}", timeout.Token)
                .ConfigureAwait(false);
            return;
        }

        if (options.EnableWebSocket && request.Value.Method == "GET" &&
            headers.TryGetValue("Upgrade", out var upgrade) &&
            upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
        {
            if (!headers.TryGetValue("Sec-WebSocket-Key", out var wsKey) || wsKey.Length > 64 ||
                headers.GetValueOrDefault("Sec-WebSocket-Version") != "13") return;
            try
            {
                if (Convert.FromBase64String(wsKey).Length != 16) return;
            }
            catch (FormatException)
            {
                return;
            }

            var accept =
                Convert.ToBase64String(
                    SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream
                .WriteAsync(
                    Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),
                    timeout.Token).ConfigureAwait(false);
            using var websocket = WebSocket.CreateFromStream(stream,
                new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
            await HandleWebSocketAsync(websocket, applicationId!, cancellationToken).ConfigureAwait(false);
            return;
        }

        var chunked = headers.GetValueOrDefault("Transfer-Encoding")
            ?.Equals("chunked", StringComparison.OrdinalIgnoreCase) == true;
        var hasLength = int.TryParse(headers.GetValueOrDefault("Content-Length"), out var length);
        if (!options.EnableHttp || request.Value.Method != "POST" || uri.AbsolutePath != "/rpc" ||
            (chunked
                ? headers.ContainsKey("Content-Length")
                : headers.ContainsKey("Transfer-Encoding") || !hasLength || length < 1 ||
                  length > options.MaxPayloadBytes))
        {
            await RpcHttpProtocol.WriteResponseAsync(stream, 400, "Bad Request", "{}", timeout.Token)
                .ConfigureAwait(false);
            return;
        }

        var payload = chunked
            ? await RpcHttpProtocol.ReadChunkedBodyAsync(stream, options.MaxPayloadBytes, timeout.Token)
                .ConfigureAwait(false)
            : new byte[length];
        if (!chunked) await stream.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
        using var document = Parse(payload);
        // HTTP has no persistent connection to own activity: a process id is required for lifecycle cleanup.
        var root = document.RootElement;
        if (!RpcActivityCommandHandler.TryGet(root, "args", out var args) ||
            !RpcActivityCommandHandler.TryGet(args, "pid", out var pid) ||
            pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var processId) || processId <= 0)
        {
            await RpcHttpProtocol.WriteResponseAsync(stream, 400, "Bad Request", "{}", timeout.Token)
                .ConfigureAwait(false);
            return;
        }

        var result = _commands.Handle($"http:{applicationId}:{processId}", applicationId!, root);
        await RpcHttpProtocol.WriteResponseAsync(stream, 200, "OK",
                JsonSerializer.Serialize(result, GameActivityJsonContext.Default.RpcActivityResponse),
                timeout.Token)
            .ConfigureAwait(false);
    }

    private async Task HandleWebSocketAsync(WebSocket websocket, string applicationId,
        CancellationToken cancellationToken)
    {
        var key = Guid.NewGuid().ToString("N");
        await websocket.SendAsync(ReadyPayload, WebSocketMessageType.Text, true, cancellationToken)
            .ConfigureAwait(false);
        var buffer = new byte[options.MaxPayloadBytes];
        await using var messages = CreateMessageLimiter();
        try
        {
            while (websocket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (length == buffer.Length) return;
                    result = await websocket.ReceiveAsync(buffer.AsMemory(length), cancellationToken)
                        .ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Text) return;
                    length += result.Count;
                } while (!result.EndOfMessage);

                if (!AcceptRate(messages)) return;
                using var document = Parse(buffer.AsMemory(0, length));
                await websocket.SendAsync(Serialize(_commands.Handle(key, applicationId, document.RootElement)),
                    WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            publish(key, null);
        }
    }

    private static bool Handshake(JsonElement root, out string applicationId)
    {
        applicationId = RpcActivityCommandHandler.Text(root, "client_id", 32) ?? "";
        return RpcActivityCommandHandler.TryGet(root, "v", out var version) &&
               version.ValueKind == JsonValueKind.Number &&
               version.TryGetInt32(out var v) && v == 1 && ValidApplicationId(applicationId);
    }

    private static bool ValidApplicationId(string? value)
    {
        return value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiDigit);
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
    }

    private static byte[] Serialize(RpcActivityResponse value)
    {
        return JsonSerializer.SerializeToUtf8Bytes(value, GameActivityJsonContext.Default.RpcActivityResponse);
    }

    private static FixedWindowRateLimiter CreateMessageLimiter()
    {
        return new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 30,
            Window = TimeSpan.FromSeconds(1),
            AutoReplenishment = false,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }

    private static bool AcceptRate(FixedWindowRateLimiter messages)
    {
        messages.TryReplenish();
        using var lease = messages.AttemptAcquire();
        return lease.IsAcquired;
    }

    private static bool IsTransportFailure(Exception ex)
    {
        return ex is IOException or SocketException
            or OperationCanceledException or ObjectDisposedException or JsonException or WebSocketException
            or ArgumentException or FormatException or UnauthorizedAccessException;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _tcp?.Stop();
        _unix?.Dispose();
        await Task.WhenAll(_listeners).ConfigureAwait(false);
        await Task.WhenAll(_connections.Values).ConfigureAwait(false);
        if (_unixPath is not null)
            try
            {
                File.Delete(_unixPath);
            }
            catch (IOException)
            {
            }

        await _linkedCancellation.DisposeAsync().ConfigureAwait(false);
        _shutdown.Dispose();
        _slots.Dispose();
    }
}
