using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Timeout;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Applies bounded retries to safe server reads while leaving transfer and mutation lifecycles with their owners.</summary>
public static class AppHttpResilience
{
    private static readonly HttpRequestOptionsKey<bool> CallerOwnsRetry = new("Rokat.CallerOwnsRetry");
    private static readonly HttpRequestOptionsKey<int> MaximumReadBytes = new("Rokat.MaximumReadBytes");
    private static readonly ResiliencePropertyKey<int> ReadyImageThrottledRetries = new("Rokat.ThrottledRetries");
    private static readonly ResiliencePropertyKey<bool> ReadyImageIsPreview = new("Rokat.IsPreview");

    internal static void MarkCallerOwnsRetry(HttpRequestMessage request) => request.Options.Set(CallerOwnsRetry, true);

    public static HttpMessageHandler CreateHandler(HttpMessageHandler innerHandler, TimeSpan? timeout = null)
    {
        return new ReadHandler(innerHandler, BuildReadPipeline(timeout ?? TimeSpan.FromSeconds(10)));
    }

    /// <summary>Retries a complete anonymous bounded GET before handing its bytes to image decoders or catalog parsers.</summary>
    public static HttpMessageHandler CreateBufferedHandler(HttpMessageHandler innerHandler, TimeSpan timeout,
        int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        // Public artwork may use a file-shaped URL; authenticated upload exclusions must not bypass its byte budget.
        return new ReadHandler(new BufferedReadHandler(innerHandler, maximumBytes), BuildReadPipeline(timeout),
            true);
    }

    /// <summary>Requests anonymous bytes with a per-request limit inside the configured buffered read deadline.</summary>
    public static async Task<(byte[] Bytes, string? MediaType)> ReadBytesAsync(HttpClient client, Uri address,
        int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Options.Set(MaximumReadBytes, maximumBytes);
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return bytes.Length > maximumBytes
            ? throw new InvalidDataException("The image exceeds its encoded size limit.")
            : (bytes, response.Content.Headers.ContentType?.MediaType);
    }

    private static ResiliencePipeline<HttpResponseMessage> BuildReadPipeline(TimeSpan timeout)
    {
        return new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddTimeout(timeout)
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromMilliseconds(250),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                DelayGenerator = arguments =>
                {
                    if (arguments.Outcome.Result is not { } response || HttpRetryAfter.Read(response) is not { } delay)
                        return default;
                    var backoff = TimeSpan.FromMilliseconds(250 * (1 << arguments.AttemptNumber));
                    return new ValueTask<TimeSpan?>(ApiRetryDelay.WithJitter(backoff, delay));
                }
            })
            .AddTimeout(timeout)
            .Build();
    }

    internal static async Task<HttpResponseMessage> ReadReadyImageAsync(HttpClient client, Uri address,
        string accessToken, string? entityTag, bool preview, CancellationToken cancellationToken)
    {
        var context = ResilienceContextPool.Shared.Get(cancellationToken);
        try
        {
            context.Properties.Set(ReadyImageThrottledRetries, 0);
            context.Properties.Set(ReadyImageIsPreview, preview);
            return await ReadyImagePipeline.Instance.ExecuteAsync<HttpResponseMessage, ReadyImageRequest>(
                static async (execution, state) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, state.Address);
                    MarkCallerOwnsRetry(request);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", state.AccessToken);
                    if (state.EntityTag is not null)
                        request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(state.EntityTag));
                    return await state.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        execution.CancellationToken).ConfigureAwait(false);
                }, context, new ReadyImageRequest(client, address, accessToken, entityTag)).ConfigureAwait(false);
        }
        catch (TimeoutRejectedException exception)
        {
            throw new OperationCanceledException("The image read timed out.", exception, cancellationToken);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private readonly record struct ReadyImageRequest(HttpClient Client, Uri Address, string AccessToken,
        string? EntityTag);

    /// <summary>Shares the ready-image policy across reads while keeping retries local to each execution.</summary>
    private static class ReadyImagePipeline
    {
        public static readonly ResiliencePipeline<HttpResponseMessage> Instance =
            new ResiliencePipelineBuilder<HttpResponseMessage>()
                .AddTimeout(TimeSpan.FromSeconds(150))
                .AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = int.MaxValue,
                    ShouldHandle = static arguments => new ValueTask<bool>(
                        !arguments.Context.CancellationToken.IsCancellationRequested &&
                        arguments.Outcome.Result is { } response &&
                        ((response.StatusCode == HttpStatusCode.TooManyRequests &&
                          arguments.Context.Properties.GetValue(ReadyImageThrottledRetries, 0) < 3) ||
                         (arguments.Context.Properties.GetValue(ReadyImageIsPreview, false) &&
                          response.StatusCode == HttpStatusCode.Accepted))),
                    DelayGenerator = static arguments => new ValueTask<TimeSpan?>(ApiRetryDelay.WithJitter(
                        HttpRetryAfter.Read(arguments.Outcome.Result!) ?? TimeSpan.FromSeconds(1))),
                    OnRetry = static arguments =>
                    {
                        // Polly disposes each discarded response before the cancellable retry delay.
                        if (arguments.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests) return default;
                        var current = arguments.Context.Properties.GetValue(ReadyImageThrottledRetries, 0);
                        arguments.Context.Properties.Set(ReadyImageThrottledRetries, current + 1);
                        return default;
                    }
                })
                .AddTimeout(TimeSpan.FromSeconds(10))
                .Build();
    }

    private static bool HasOwnedRetry(HttpRequestMessage request)
    {
        return request.Method != HttpMethod.Get && request.Method != HttpMethod.Head ||
               request.Options.TryGetValue(CallerOwnsRetry, out var owned) && owned ||
               request.Headers.Contains("Tus-Resumable") ||
               request.RequestUri?.AbsolutePath.StartsWith("/api/v1/files/", StringComparison.Ordinal) == true;
    }

    /// <summary>Buffers successful read bodies under their retry deadline without retrying invalid content or size violations.</summary>
    private sealed class BufferedReadHandler(HttpMessageHandler innerHandler, int maximumBytes)
        : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is not null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException(
                    "Public image and catalog reads must not carry profile credentials.");
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            try
            {
                if (request.Method != HttpMethod.Get || !response.IsSuccessStatusCode)
                    return response;
                var limit = request.Options.TryGetValue(MaximumReadBytes, out var requested)
                    ? Math.Min(maximumBytes, requested)
                    : maximumBytes;
                var original = response.Content;
                var length = original.Headers.ContentLength;
                if (length > limit) throw new InvalidDataException("The response exceeds its encoded size limit.");
                await using var source = await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var bytes = new MemoryStream();
                var buffer = new byte[16 * 1024];
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (bytes.Length + count > limit)
                        throw new InvalidDataException("The response exceeds its encoded size limit.");
                    bytes.Write(buffer, 0, count);
                }

                if (length is { } expected && bytes.Length != expected)
                    throw new HttpRequestException("The response body ended before its declared length.");
                cancellationToken.ThrowIfCancellationRequested();
                var content = new ByteArrayContent(bytes.ToArray());
                foreach (var header in original.Headers)
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = content;
                original.Dispose();
                return response;
            }
            catch (InvalidDataException)
            {
                // Invalid or oversized content is terminal even when it is discovered while receiving the body.
                response.Dispose();
                throw;
            }
            catch (IOException exception)
            {
                response.Dispose();
                throw new HttpRequestException("The response body could not be received.", exception);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    /// <summary>Preserves the transport's existing cancellation-based timeout mapping around the HTTP resilience handler.</summary>
    private sealed class ReadHandler : ResilienceHandler
    {
        public ReadHandler(HttpMessageHandler innerHandler, ResiliencePipeline<HttpResponseMessage> pipeline,
            bool anonymousBody = false)
            : base(request => (anonymousBody
                ? request.Method != HttpMethod.Get && request.Method != HttpMethod.Head
                : HasOwnedRetry(request))
                ? ResiliencePipeline<HttpResponseMessage>.Empty
                : pipeline)
        {
            InnerHandler = innerHandler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutRejectedException exception)
            {
                throw new OperationCanceledException("The server read timed out.", exception, cancellationToken);
            }
        }
    }
}
