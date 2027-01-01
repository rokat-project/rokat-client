#nullable enable

using System.Runtime.InteropServices;
using System.Diagnostics;
using Rokat.Client.Core.Diagnostics;
using System.Text.Json;
using Rokat.Client.Core.Transport;
using Rokat.Contracts.Transport;
using Rokat.Client.Transport.Diagnostics;
using Rokat.Client.Transport.Generated;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Transport.Http;

/// <summary>Executes generated JSON operations through the existing bounded response, clock and error policies.</summary>
public sealed partial class HttpAppApi
{
    private Task<T> InvokeAuthenticatedAsync<T>(Uri address, string accessToken,
        Func<GeneratedAppApiClient, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
        int maximumResponseBytes = MaximumResponseBytes, bool maintenance = false, bool callerOwnsRetry = false,
        bool suppressFailureLogging = false, int? maximumErrorResponseBytes = null)
    {
        ValidateAccessToken(accessToken);
        return InvokeGeneratedAsync(address, accessToken, operation, cancellationToken, maximumResponseBytes,
            maintenance, callerOwnsRetry, suppressFailureLogging, maximumErrorResponseBytes: maximumErrorResponseBytes);
    }

    private Task InvokeAuthenticatedAsync(Uri address, string accessToken,
        Func<GeneratedAppApiClient, CancellationToken, Task> operation, CancellationToken cancellationToken,
        int maximumResponseBytes = MaximumResponseBytes, bool maintenance = false, bool suppressFailureLogging = false)
    {
        ValidateAccessToken(accessToken);
        return InvokeGeneratedAsync(address, accessToken, operation, cancellationToken, maximumResponseBytes,
            maintenance, suppressFailureLogging);
    }

    // Callers that must check the token before other request arguments validate it at their entry point.
    private async Task<T> InvokeGeneratedAsync<T>(Uri address, string? accessToken,
        Func<GeneratedAppApiClient, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
        int maximumResponseBytes = MaximumResponseBytes, bool maintenance = false, bool callerOwnsRetry = false,
        bool suppressFailureLogging = false, ServerRequestAuthority? authority = null,
        int? maximumErrorResponseBytes = null)
    {
        ValidateAddress(address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(maintenance ? TimeSpan.FromSeconds(330) : TimeSpan.FromSeconds(10));
        var started = _clock.GetTimestamp();
        var diagnosticStarted = Stopwatch.GetTimestamp();
        ServerIdentity? peer = null;
        int? responseStatusCode = null;
        string? requestId = null;
        var client = new GeneratedAppApiClient(address.GetLeftPart(UriPartial.Authority),
            maintenance ? maintenanceHttpClient ?? httpClient : httpClient)
        {
            Origin = address,
            AccessToken = accessToken,
            RequestAuthority = authority,
            CallerOwnsRetry = callerOwnsRetry,
            ReadResponse = async (response, fileOperation, token) =>
            {
                peer = RokatHttp.GetPeer(response.RequestMessage);
                responseStatusCode = (int)response.StatusCode;
                requestId = response.Headers.TryGetValues("X-Request-Id", out var values)
                    ? DiagnosticRequestId.Normalize(values.FirstOrDefault())
                    : null;
                var limit = response.IsSuccessStatusCode ? maximumResponseBytes : maximumErrorResponseBytes ?? maximumResponseBytes;
                var body = await ReadBoundedAsync(response, limit, token).ConfigureAwait(false);
                ObserveServerClock(address, response.Headers.Date, started);
                if (!response.IsSuccessStatusCode)
                    throw CreateResponseError(response, body, fileOperation);
                // Generated deserialization sees only the already bounded body, never the remote stream.
                var original = response.Content;
                // The bounded reader owns a non-pooled array; preserve its exact populated range.
                var buffered = MemoryMarshal.TryGetArray(body, out var bytes)
                    ? new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count)
                    : new ByteArrayContent(body.ToArray());
                foreach (var header in original.Headers)
                    buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = buffered;
                original.Dispose();
            }
        };
        try
        {
            var result = await operation(client, timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result is ServerInfoResponse info && peer is not null)
            {
                if (info.InstanceId != peer.InstanceId)
                    throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
                result = (T)(object)(info with { IdentityKey = peer.PublicKey });
            }
            RecordDiagnostic(null);
            return result;
        }
        catch (Exception exception) when (exception is GeneratedAppApiException or JsonException)
        {
            var translated = new AppApiException(AppApiError.InvalidResponse);
            RecordDiagnostic(ClientDiagnosticError.InvalidResponse);
            if (!suppressFailureLogging && !client.IsDirectMessageOperation)
                ClientFailureDiagnostics.Record(translated, "Http.GeneratedOperation", ClientFailureLevel.Error,
                stage: client.DiagnosticOperation.ToString(), statusCode: responseStatusCode,
                requestId: requestId, failureCode: "InvalidResponse",
                durationMilliseconds: Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds,
                diagnosticSourceException: exception);
            throw translated;
        }
        catch (AppApiException exception)
        {
            var classification = AppApiDiagnostics.Classify(exception);
            RecordDiagnostic(classification, exception.ServerCode);
            if (!suppressFailureLogging && !client.IsDirectMessageOperation && ShouldLogTransportFailure(exception, classification))
                ClientFailureDiagnostics.Record(exception, "Http.GeneratedOperation",
                    classification == ClientDiagnosticError.InvalidResponse
                        ? ClientFailureLevel.Error
                        : ClientFailureLevel.Warning,
                    stage: client.DiagnosticOperation.ToString(), statusCode: responseStatusCode ?? exception.StatusCode,
                    requestId: requestId ?? exception.RequestId,
                    failureCode: classification == ClientDiagnosticError.InvalidResponse
                        ? "InvalidResponse"
                        : ApiErrorCodes.IsKnown(exception.ServerCode) ? exception.ServerCode : null,
                    durationMilliseconds: Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            var translated = new AppApiException(AppApiError.Unreachable);
            RecordDiagnostic(ClientDiagnosticError.Unreachable);
            if (!suppressFailureLogging && !client.IsDirectMessageOperation)
                ClientFailureDiagnostics.Record(translated, "Http.GeneratedOperation", ClientFailureLevel.Warning,
                stage: client.DiagnosticOperation.ToString(), statusCode: responseStatusCode, requestId: requestId,
                durationMilliseconds: Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds,
                diagnosticSourceException: exception);
            throw translated;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            var translated = new AppApiException(AppApiError.Timeout);
            RecordDiagnostic(ClientDiagnosticError.Timeout);
            if (!suppressFailureLogging && !client.IsDirectMessageOperation)
                ClientFailureDiagnostics.Record(translated, "Http.GeneratedOperation", ClientFailureLevel.Warning,
                stage: client.DiagnosticOperation.ToString(), statusCode: responseStatusCode, requestId: requestId,
                durationMilliseconds: Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds,
                diagnosticSourceException: exception);
            throw translated;
        }
        catch (OperationCanceledException)
        {
            RecordDiagnostic(ClientDiagnosticError.Cancelled);
            throw;
        }
        catch (Exception exception)
        {
            var elapsed = Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds;
            RecordDiagnostic(ClientDiagnosticError.Unexpected);
            if (!suppressFailureLogging && !client.IsDirectMessageOperation)
                ClientFailureDiagnostics.Record(exception, "Http.GeneratedOperation", ClientFailureLevel.Error,
                stage: client.DiagnosticOperation.ToString(), statusCode: responseStatusCode,
                requestId: requestId, durationMilliseconds: elapsed);
            throw;
        }

        void RecordDiagnostic(ClientDiagnosticError? error, string? serverError = null)
        {
            ClientOperationalDiagnostics.Record(new ClientOperationalDiagnostic(DateTimeOffset.UtcNow,
                client.DiagnosticCategory, client.DiagnosticOperation,
                Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds, responseStatusCode, error, requestId,
                ServerError: ApiErrorCodes.IsKnown(serverError) ? serverError : null));
        }
    }

    private static bool ShouldLogTransportFailure(AppApiException exception, ClientDiagnosticError classification)
    {
        return classification is ClientDiagnosticError.InvalidResponse or ClientDiagnosticError.Unreachable or
                   ClientDiagnosticError.Timeout or ClientDiagnosticError.Unexpected ||
               exception.StatusCode is >= 500 or 408;
    }

    private Task InvokeGeneratedAsync(Uri address, string? accessToken,
        Func<GeneratedAppApiClient, CancellationToken, Task> operation, CancellationToken cancellationToken,
        int maximumResponseBytes = MaximumResponseBytes, bool maintenance = false, bool suppressFailureLogging = false,
        ServerRequestAuthority? authority = null) =>
        InvokeGeneratedAsync<object?>(address, accessToken, async (client, token) =>
        {
            await operation(client, token).ConfigureAwait(false);
            return null;
        }, cancellationToken, maximumResponseBytes, maintenance, suppressFailureLogging: suppressFailureLogging,
            authority: authority);
}
