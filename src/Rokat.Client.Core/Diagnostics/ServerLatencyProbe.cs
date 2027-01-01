using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Diagnostics;

/// <summary>Measures application HTTP round trips with a warm connection, nonce validation and a five-sample median.</summary>
public sealed class ServerLatencyProbe : IDisposable
{
    private readonly HttpClient _client = new(ServerHttpTransport.CreatePreviewHandler())
    { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<double> MeasureAsync(Uri address, CancellationToken cancellationToken)
    {
        await SampleAsync(address, cancellationToken).ConfigureAwait(false);
        var samples = new double[5];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = await SampleAsync(address, cancellationToken).ConfigureAwait(false);
            if (i + 1 < samples.Length) await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        Array.Sort(samples);
        return samples[2];
    }

    private async Task<double> SampleAsync(Uri address, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var nonce = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(address, $"{ProtocolConstants.ServerPingPath}?nonce={nonce}"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        var started = Stopwatch.GetTimestamp();
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (response.StatusCode != HttpStatusCode.NoContent ||
            !response.Headers.TryGetValues("X-Rokat-Ping", out var values) || values.SingleOrDefault() != nonce)
            throw new HttpRequestException("Invalid server ping response.");
        return elapsed;
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
