using System.Buffers;
using System.Diagnostics;
using System.Net;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Diagnostics;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Http;

/// <summary>Performs authenticated conditional image reads without treating validation failures as cache hits.</summary>
public sealed partial class HttpAppApi : IImageFileApi
{
    private static void ReportAssetReadFailure(Exception error, string stage, long started, int? statusCode,
        string? requestId, Guid? channelId = null, Exception? diagnosticSource = null)
    {
        if (error is AppApiException api && !ShouldLogTransportFailure(api, AppApiDiagnostics.Classify(api))) return;
        if ((diagnosticSource ?? error) is HttpRequestException { StatusCode: { } httpStatus })
        {
            if ((int)httpStatus is >= 400 and < 500 and not 408) return;
            statusCode ??= (int)httpStatus;
        }

        var failureCode = error switch
        {
            AppApiException app => app.Code.ToString(),
            OperationCanceledException => "Timeout",
            HttpRequestException or IOException => "TransportFailure",
            _ => "UnexpectedFailure"
        };
        ClientFailureDiagnostics.Record(error, "Http.ReadOptionalImage", stage: stage, statusCode: statusCode,
            requestId: requestId, channelId: channelId, failureCode: failureCode,
            durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            diagnosticSourceException: diagnosticSource);
    }

    public async Task<ImageFileResponse> ReadImageFileAsync(Uri serverAddress, string accessToken, Guid id,
        bool attachment, bool preview, long maximumBytes, string? entityTag, CancellationToken cancellationToken)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        if (id == Guid.Empty || maximumBytes <= 0 || maximumBytes > 64L * 1024 * 1024)
            throw new ArgumentException("Invalid image identity or size limit.");
        var path = attachment ? $"/api/v1/files/attachments/{id:D}" : $"{ProtocolConstants.FileCatalogPath}/{id:D}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        using var response = await ReadReadyImageAsync(
            new Uri(serverAddress, path + (preview ? "/preview" : "/download")),
            accessToken, entityTag, preview, timeout.Token).ConfigureAwait(false);
        var version = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            if (entityTag is null || version != entityTag || response.Headers.CacheControl?.NoStore == true)
                throw new InvalidDataException("Unexpected image validation response.");
            return new ImageFileResponse(version, null);
        }

        if (!response.IsSuccessStatusCode)
            throw await FileResponseErrorAsync(response, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("The image response is incomplete or too large.");
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var content = await ReadImageContentAsync(source, response.Content.Headers.ContentLength,
            checked((int)maximumBytes), timeout.Token).ConfigureAwait(false);
        return new ImageFileResponse(response.Headers.CacheControl?.NoStore == true ? null : version, content);
    }

    private static async Task<byte[]> ReadImageContentAsync(Stream source, long? contentLength, int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (contentLength is { } expected)
        {
            if (expected <= 0 || expected > maximumBytes)
                throw new InvalidDataException("The image response is incomplete or too large.");
            // The returned array owns the result; no MemoryStream capacity growth or final full copy.
            var content = GC.AllocateUninitializedArray<byte>(checked((int)expected));
            try
            {
                await source.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("The image response is incomplete.", exception);
            }

            await RequireImageEndAsync(source, cancellationToken).ConfigureAwait(false);
            return content;
        }

        // Fill each rented block, even on a highly fragmented stream. Renting once per short
        // network read could retain thousands of mostly empty arrays despite the byte limit.
        const int chunkBytes = 64 * 1024;
        var chunks = new List<(byte[] Buffer, int Count)>();
        byte[]? pending = null;
        var total = 0;
        try
        {
            while (total < maximumBytes)
            {
                var requested = Math.Min(chunkBytes, maximumBytes - total);
                pending = ArrayPool<byte>.Shared.Rent(requested);
                var count = await source.ReadAtLeastAsync(pending.AsMemory(0, requested), requested,
                    false, cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                chunks.Add((pending, count));
                pending = null;
                total += count;
                if (count < requested) break;
            }

            if (total == 0) throw new InvalidDataException("The image response is incomplete.");
            if (total == maximumBytes) await RequireImageEndAsync(source, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var content = GC.AllocateUninitializedArray<byte>(total);
            var offset = 0;
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                chunk.Buffer.AsSpan(0, chunk.Count).CopyTo(content.AsSpan(offset));
                offset += chunk.Count;
            }

            return content;
        }
        finally
        {
            if (pending is not null) ArrayPool<byte>.Shared.Return(pending);
            foreach (var chunk in chunks) ArrayPool<byte>.Shared.Return(chunk.Buffer);
        }
    }

    private static async Task RequireImageEndAsync(Stream source, CancellationToken cancellationToken)
    {
        var probe = ArrayPool<byte>.Shared.Rent(1);
        try
        {
            if (await source.ReadAsync(probe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The image exceeds its declared length or size limit.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe);
        }
    }

    private Task<HttpResponseMessage> ReadReadyImageAsync(Uri address, string accessToken, string? entityTag,
        bool preview, CancellationToken cancellationToken)
    {
        return AppHttpResilience.ReadReadyImageAsync(httpClient, address, accessToken, entityTag, preview,
            cancellationToken);
    }
}
