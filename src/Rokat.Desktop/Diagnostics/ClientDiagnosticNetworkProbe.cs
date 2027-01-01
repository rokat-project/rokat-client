using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Measures DNS, TCP and the Rokat ping response with no credentials and no redirect.</summary>
internal static class ClientDiagnosticNetworkProbe
{
    internal static async Task<ClientDiagnosticNetwork> ReadAsync(Uri server, bool includeServerAddress,
        CancellationToken cancellationToken)
    {
        var report = new ClientDiagnosticNetwork(includeServerAddress ? server.GetLeftPart(UriPartial.Authority) : null,
            server.Scheme);
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(server))
            return report with { Result = "unsupportedAddress" };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var dnsStatus = "notStarted";
        var tcpStatus = "notStarted";
        int? ipv4 = null;
        int? ipv6 = null;
        double? dnsMilliseconds = null;
        double? tcpMilliseconds = null;
        using var handler = ServerHttpTransport.CreatePreviewHandler(connectCallback: async (connection, ct) =>
        {
            var started = Stopwatch.GetTimestamp();
            dnsStatus = "failed";
            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(connection.DnsEndPoint.Host, ct).ConfigureAwait(false);
                ipv4 = addresses.Count(ip => ip.AddressFamily == AddressFamily.InterNetwork);
                ipv6 = addresses.Count(ip => ip.AddressFamily == AddressFamily.InterNetworkV6);
                if (!ClientApplicationAddressPolicy.AreSupportedAddresses(server, addresses))
                {
                    dnsStatus = "unsupportedAddress";
                    throw new HttpRequestException(HttpRequestError.NameResolutionError, "Unsupported DNS result");
                }
                dnsStatus = "ok";
            }
            finally
            {
                dnsMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            started = Stopwatch.GetTimestamp();
            tcpStatus = "failed";
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, connection.DnsEndPoint.Port, ct).ConfigureAwait(false);
                tcpStatus = "ok";
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            finally
            {
                tcpMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        var nonce = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(server, $"{ProtocolConstants.ServerPingPath}?nonce={nonce}"));
        var began = Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            var verified = response.StatusCode == HttpStatusCode.NoContent &&
                           response.Headers.TryGetValues("X-Rokat-Ping", out var values) &&
                           values.Take(2).SequenceEqual([nonce], StringComparer.Ordinal);
            var requestId = response.Headers.TryGetValues("X-Request-Id", out var requestIds)
                ? DiagnosticRequestId.Normalize(requestIds.FirstOrDefault()) : null;
            report = report with
            {
                Result = verified ? "ok" : "invalidPingResponse",
                HttpStatus = (int)response.StatusCode,
                RequestId = requestId,
                Tls = server.Scheme == Uri.UriSchemeHttps ? "ok" : null
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            report = report with { Result = "timeout" };
        }
        catch (HttpRequestException exception)
        {
            report = report with
            {
                Result = exception.HttpRequestError.ToString(),
                Tls = exception.HttpRequestError == HttpRequestError.SecureConnectionError ? "failed" : null
            };
        }

        return report with
        {
            Dns = dnsStatus,
            Tcp = tcpStatus,
            IPv4Answers = ipv4,
            IPv6Answers = ipv6,
            DnsMilliseconds = dnsMilliseconds,
            TcpMilliseconds = tcpMilliseconds,
            HttpRoundTripMilliseconds = Stopwatch.GetElapsedTime(began).TotalMilliseconds
        };
    }
}

internal sealed record ClientDiagnosticNetwork(string? Server, string Scheme, string? Result = null, string? Dns = null,
    string? Tcp = null, string? Tls = null, int? IPv4Answers = null, int? IPv6Answers = null,
    double? DnsMilliseconds = null, double? TcpMilliseconds = null, double? HttpRoundTripMilliseconds = null,
    int? HttpStatus = null, string? RequestId = null);
