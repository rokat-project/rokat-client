using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Diagnostics;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Http;

/// <summary>Implements file intent, catalog and Tus resumable upload calls.</summary>
public sealed partial class HttpAppApi
{
    public async Task<FileUploadPolicyDto> GetUploadPolicyAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1FilesPolicyAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileUploadIntentDto> CreateUploadAsync(Uri serverAddress, string accessToken,
        CreateFileUploadRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        return await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1FilesUploadsAsync(request, ct), cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileUploadStatusDto> GetUploadStatusAsync(Uri serverAddress, string accessToken, Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (uploadId == Guid.Empty) throw new ArgumentException("Upload id is required.", nameof(uploadId));
        return await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, ct) => client.GetApiV1FilesUploadsUploadIdStatusAsync(uploadId, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Uri> CreateTusUploadAsync(Uri tusEndpoint, string accessToken, Guid uploadId, string fileName,
        string? contentType, long length, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        ClientDiagnosticError? error = null;
        try
        {
            using var request = CreateTusRequest(HttpMethod.Post, tusEndpoint, accessToken);
            if (uploadId == Guid.Empty || length <= 0) throw new ArgumentException("Invalid upload metadata.");
            request.Headers.TryAddWithoutValidation("Upload-Length",
                length.ToString(CultureInfo.InvariantCulture));
            var metadata =
                $"rokat-upload-id {Convert.ToBase64String(Encoding.UTF8.GetBytes(uploadId.ToString("D")))},filename {Convert.ToBase64String(Encoding.UTF8.GetBytes(fileName))}";
            if (!string.IsNullOrWhiteSpace(contentType))
                metadata += $",contentType {Convert.ToBase64String(Encoding.UTF8.GetBytes(contentType))}";
            request.Headers.TryAddWithoutValidation("Upload-Metadata", metadata);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (!response.IsSuccessStatusCode)
                throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);
            var location = response.Headers.Location ?? throw new AppApiException(AppApiError.InvalidResponse);
            return FileUploadEndpointPolicy.RequireSameOrigin(tusEndpoint, new Uri(tusEndpoint, location));
        }
        catch (Exception exception)
        {
            error = GetFileDiagnosticError(exception, cancellationToken);
            RecordUnexpectedFileFailure(exception, error, ClientDiagnosticOperation.FileUploadCreate, started,
                statusCode, requestId);
            throw;
        }
        finally
        {
            RecordFileDiagnostic(ClientDiagnosticOperation.FileUploadCreate, started, statusCode, error,
                requestId: requestId);
        }
    }

    public async Task<long> GetTusOffsetAsync(Uri tusEndpoint, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        ClientDiagnosticError? error = null;
        try
        {
            using var request = CreateTusRequest(HttpMethod.Head, tusEndpoint, accessToken);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (!response.IsSuccessStatusCode)
                throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);
            return ReadUploadOffset(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error = ClientDiagnosticError.Timeout;
            throw new AppApiException(AppApiError.Timeout);
        }
        catch (Exception exception)
        {
            error = GetFileDiagnosticError(exception, cancellationToken);
            RecordUnexpectedFileFailure(exception, error, ClientDiagnosticOperation.FileUploadOffset, started,
                statusCode, requestId);
            throw;
        }
        finally
        {
            RecordFileDiagnostic(ClientDiagnosticOperation.FileUploadOffset, started, statusCode, error,
                requestId: requestId);
        }
    }

    public async Task<long> UploadChunkAsync(Uri tusEndpoint, string accessToken, Stream content, long offset,
        long totalLength, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        long? transferred = null;
        ClientDiagnosticError? error = null;
        try
        {
            using var request = CreateTusRequest(HttpMethod.Patch, tusEndpoint, accessToken);
            ArgumentNullException.ThrowIfNull(content);
            if (offset < 0 || totalLength < offset) throw new ArgumentOutOfRangeException(nameof(offset));
            request.Headers.TryAddWithoutValidation("Upload-Offset",
                offset.ToString(CultureInfo.InvariantCulture));

            var body = new StreamContent(content);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            request.Content = body;
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (!response.IsSuccessStatusCode)
                throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);
            var next = ReadUploadOffset(response);
            if (next < offset || next > totalLength) throw new AppApiException(AppApiError.InvalidResponse);
            transferred = next - offset;
            return next;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error = ClientDiagnosticError.Timeout;
            throw new AppApiException(AppApiError.Timeout);
        }
        catch (Exception exception)
        {
            error = GetFileDiagnosticError(exception, cancellationToken);
            RecordUnexpectedFileFailure(exception, error, ClientDiagnosticOperation.FileUploadChunk, started,
                statusCode, requestId);
            throw;
        }
        finally
        {
            RecordFileDiagnostic(ClientDiagnosticOperation.FileUploadChunk, started, statusCode, error, transferred,
                requestId);
        }
    }

    public async Task<FileCatalogResponse> GetCatalogAsync(Uri serverAddress, string accessToken, Guid? folderId = null,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        int? offset = cursor switch
        {
            null => null,
            _ when int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                => parsed,
            _ => throw new ArgumentException("The catalog continuation must be a non-negative offset.", nameof(cursor))
        };

        return await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1FilesCatalogAsync(folderId, cursor: offset, cancellationToken: token),
            cancellationToken).ConfigureAwait(false);
    }

    public Task CancelUploadIntentAsync(Uri serverAddress, string accessToken, Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1FilesUploadsUploadIdGuidAsync(uploadId, ct), cancellationToken);
    }

    public async Task<CatalogFileDto> PublishCatalogFileAsync(Uri serverAddress, string accessToken,
        PublishCatalogFileRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        return await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, ct) => client.PostApiV1FilesCatalogPublishAsync(request, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<FileFolderDto> CreateFolderAsync(Uri serverAddress, string accessToken,
        CreateFileFolderRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1FilesFoldersAsync(request, ct), cancellationToken);
    }

    public Task<IReadOnlyList<FileFolderDto>> GetFoldersAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1FilesFoldersAsync(ct), cancellationToken);
    }

    public Task<FileFolderDto> UpdateFolderAsync(Uri serverAddress, string accessToken, Guid folderId,
        UpdateFileFolderRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1FilesFoldersFolderIdAsync(folderId, request, ct), cancellationToken);
    }

    public Task DeleteFolderAsync(Uri serverAddress, string accessToken, Guid folderId, long version,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.DeleteApiV1FilesFoldersFolderIdAsync(folderId, version, ct), cancellationToken);
    }

    public Task<CatalogFileDto> UpdateCatalogFileAsync(Uri serverAddress, string accessToken, Guid id,
        UpdateCatalogFileRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1FilesCatalogCatalogFileIdAsync(id, request, ct), cancellationToken);
    }

    public Task DeleteCatalogFileAsync(Uri serverAddress, string accessToken, Guid id,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.DeleteApiV1FilesCatalogCatalogFileIdAsync(id, token), cancellationToken);
    }

    public async Task ReadFileAsync(Uri serverAddress, string accessToken, Guid id, bool attachment, bool preview,
        Stream destination,
        long maximumBytes, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        if (id == Guid.Empty || maximumBytes <= 0) throw new ArgumentException("Invalid file identity or size limit.");
        var path = attachment ? $"/api/v1/files/attachments/{id:D}" : $"{ProtocolConstants.FileCatalogPath}/{id:D}";
        await ReadFileCoreAsync(new Uri(serverAddress, path + (preview ? "/preview" : "/download")),
            accessToken, destination, maximumBytes, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadFileCoreAsync(Uri sourceUri, string accessToken, Stream destination, long maximumBytes,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        long total = 0;
        ClientDiagnosticError? error = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, sourceUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (!response.IsSuccessStatusCode)
                throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);

            if (response.Content.Headers.ContentLength > maximumBytes)
                throw new AppApiException(AppApiError.InvalidResponse);
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                while (true)
                {
                    var count = await source.ReadAsync(buffer.AsMemory(0, 81920), cancellationToken).ConfigureAwait(false);
                    if (count == 0) break;
                    total = checked(total + count);
                    if (total > maximumBytes) throw new AppApiException(AppApiError.InvalidResponse);
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    progress?.Report(total);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception exception)
        {
            error = GetFileDiagnosticError(exception, cancellationToken);
            RecordUnexpectedFileFailure(exception, error, ClientDiagnosticOperation.FileDownload, started,
                statusCode, requestId);
            throw;
        }
        finally
        {
            RecordFileDiagnostic(ClientDiagnosticOperation.FileDownload, started, statusCode, error, total,
                requestId);
        }
    }

    private static HttpRequestMessage CreateTusRequest(HttpMethod method, Uri endpoint, string accessToken)
    {
        ValidateAccessToken(accessToken);
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("Tus-Resumable", "1.0.0");
        return request;
    }

    private static async Task<AppApiException> FileResponseErrorAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = await ReadBoundedAsync(response, MaximumResponseBytes, cancellationToken).ConfigureAwait(false);
        return CreateResponseError(response, body, true);
    }

    private static long ReadUploadOffset(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Upload-Offset", out var values))
            throw new AppApiException(AppApiError.InvalidResponse);
        using var offsets = values.GetEnumerator();
        if (!offsets.MoveNext()) throw new AppApiException(AppApiError.InvalidResponse);
        var value = offsets.Current;
        if (offsets.MoveNext() || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                out var offset))
            throw new AppApiException(AppApiError.InvalidResponse);
        return offset;
    }

    internal static string? ReadResponseRequestId(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Request-Id", out var values)
            ? DiagnosticRequestId.Normalize(values.FirstOrDefault())
            : null;

    private static ClientDiagnosticError GetFileDiagnosticError(Exception exception,
        CancellationToken cancellationToken) => exception switch
        {
            AppApiException apiException => AppApiDiagnostics.Classify(apiException),
            OperationCanceledException when cancellationToken.IsCancellationRequested => ClientDiagnosticError.Cancelled,
            OperationCanceledException => ClientDiagnosticError.Timeout,
            HttpRequestException or IOException => ClientDiagnosticError.Unreachable,
            _ => ClientDiagnosticError.Unexpected
        };

    private static void RecordFileDiagnostic(ClientDiagnosticOperation operation, long started, int? statusCode,
        ClientDiagnosticError? error, long? count = null, string? requestId = null)
    {
        ClientOperationalDiagnostics.Record(new ClientOperationalDiagnostic(DateTimeOffset.UtcNow,
            ClientDiagnosticCategory.FileTransfer, operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            statusCode, error, RequestId: requestId, Count: count));
    }

    private static void RecordUnexpectedFileFailure(Exception exception, ClientDiagnosticError? error,
        ClientDiagnosticOperation operation, long started, int? statusCode, string? requestId)
    {
        if (error != ClientDiagnosticError.Unexpected) return;
        var api = exception as AppApiException;
        ClientFailureDiagnostics.Record(exception, $"FileTransfer.{operation}", ClientFailureLevel.Error,
            stage: operation.ToString(), statusCode: statusCode ?? api?.StatusCode,
            requestId: requestId ?? api?.RequestId,
            failureCode: ApiErrorCodes.IsKnown(api?.ServerCode) ? api!.ServerCode : null,
            durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
}
