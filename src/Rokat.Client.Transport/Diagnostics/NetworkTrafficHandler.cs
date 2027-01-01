using System.Net;
using Rokat.Client.Core.Diagnostics;

namespace Rokat.Client.Transport.Diagnostics;

/// <summary>Measures streamed HTTP payloads, including uploads and downloads, for the server status display.</summary>
public sealed class NetworkTrafficHandler(HttpMessageHandler inner, NetworkTrafficMeter meter)
    : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var address = request.RequestUri ?? throw new InvalidOperationException("Request URI is required.");
        var traffic = meter.ForServer(address);
        if (request.Content is { } content)
            request.Content = new CountedContent(content, traffic.Sent);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.Content = new CountedContent(response.Content, traffic.Received);
        return response;
    }

    /// <summary>Counts HTTP content on its actual read or serialization path while preserving headers and streaming.</summary>
    private sealed class CountedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action<long> _count;

        public CountedContent(HttpContent inner, Action<long> count)
        {
            _inner = inner;
            _count = count;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            await using var counting = new TrafficCountingStream(stream, null, _count, true);
            await _inner.CopyToAsync(counting, cancellationToken).ConfigureAwait(false);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync()
        {
            return new TrafficCountingStream(await _inner.ReadAsStreamAsync().ConfigureAwait(false), _count, null);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            return new TrafficCountingStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                _count,
                null);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
