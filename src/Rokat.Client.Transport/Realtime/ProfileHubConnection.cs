using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Generated;

namespace Rokat.Client.Transport.Realtime;

/// <summary>Uses the validated Rokat HTTP and WebSocket transport for private profile hubs.</summary>
internal static class ProfileHubConnection
{
    internal static HubConnection Create(Uri address, string path, string? token, HttpMessageInvoker webSocketHttp,
        Action<ClientWebSocket>? connected = null) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(address, path), options =>
            {
                if (token is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.HttpMessageHandlerFactory = inner =>
                {
                    inner.Dispose();
                    return ServerHttpTransport.CreateHandler(address);
                };
                options.WebSocketFactory = async (connection, cancellationToken) =>
                {
                    if (Rokat.Contracts.Transport.RokatTransport.ClientApplicationOrigin(connection.Uri) !=
                        Rokat.Contracts.Transport.RokatTransport.ClientApplicationOrigin(address))
                        throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
                    var socket = new ClientWebSocket();
                    try
                    {
                        if (token is not null) socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
                        await socket.ConnectAsync(connection.Uri, webSocketHttp, cancellationToken).ConfigureAwait(false);
                        connected?.Invoke(socket);
                        return socket;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                };
            })
            .AddJsonProtocol(options => options.PayloadSerializerOptions.TypeInfoResolver = AppApiJsonContext.Default)
            .Build();
}
