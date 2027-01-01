using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Applies origin, credential and request-size boundaries to each generated JSON operation.</summary>
internal abstract class GeneratedAppApiClientBase
{
    internal required Uri Origin { get; init; }
    internal string? AccessToken { get; init; }
    internal ServerRequestAuthority? RequestAuthority { get; init; }
    internal bool CallerOwnsRetry { get; init; }
    internal bool IsDirectMessageOperation { get; private set; }
    internal required Func<HttpResponseMessage, bool, CancellationToken, Task> ReadResponse { get; init; }
    private bool _fileOperation;
    internal ClientDiagnosticCategory DiagnosticCategory { get; private set; }
    internal ClientDiagnosticOperation DiagnosticOperation { get; private set; }

    protected static void UpdateJsonSerializerSettings(JsonSerializerOptions settings)
    {
        settings.PropertyNameCaseInsensitive = true;
        settings.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        settings.NumberHandling = JsonNumberHandling.AllowReadingFromString;
        settings.RespectRequiredConstructorParameters = true;
        settings.TypeInfoResolver = Generated.AppApiJsonContext.Default;
    }

    // NSwag invokes both overloads. Only the final URL can be validated against the server origin.
    protected static Task PrepareRequestAsync(HttpClient _, HttpRequestMessage request, StringBuilder url,
        CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    protected Task PrepareRequestAsync(HttpClient _, HttpRequestMessage request, string url,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
            !ClientApplicationAddressPolicy.IsValidHttpOrigin(Origin) ||
            endpoint.GetLeftPart(UriPartial.Authority) != Origin.GetLeftPart(UriPartial.Authority))
            throw new AppApiException(AppApiError.InvalidAddress);
        if (AccessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        ServerHttpTransport.SetRequestAuthority(request, RequestAuthority);
        if (CallerOwnsRetry) AppHttpResilience.MarkCallerOwnsRetry(request);
        _fileOperation = endpoint.AbsolutePath.StartsWith("/api/v1/files/", StringComparison.Ordinal);
        IsDirectMessageOperation = endpoint.AbsolutePath.StartsWith("/api/v1/direct-messages/",
            StringComparison.Ordinal);
        (DiagnosticCategory, DiagnosticOperation) = Classify(endpoint.AbsolutePath, request.Method);
        var maximumRequestBytes = endpoint.AbsolutePath switch
        {
            "/api/v1/admin/appearance" => 12 * 1024 * 1024,
            "/api/v1/network/profile" => HttpAppApi.NetworkProfileRequestLimit,
            "/api/v1/network/contribution" => HttpAppApi.NetworkContributionRequestLimit,
            "/api/v1/emojis" => ServerEmojiLimits.MaximumJsonUploadBytes,
            var path when path.StartsWith("/api/v1/automod/", StringComparison.Ordinal) => 1024 * 1024,
            _ => 64 * 1024
        };
        if (request.Content is { } content && content.Headers.ContentLength > maximumRequestBytes)
            throw new AppApiException(AppApiError.InvalidResponse);
        return Task.CompletedTask;
    }

    protected Task ProcessResponseAsync(HttpClient _, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        return ReadResponse(response, _fileOperation, cancellationToken);
    }

    private static (ClientDiagnosticCategory Category, ClientDiagnosticOperation Operation) Classify(
        string path, HttpMethod method)
    {
        if (path.StartsWith("/api/v1/files/uploads", StringComparison.Ordinal))
            return (ClientDiagnosticCategory.FileTransfer, ClientDiagnosticOperation.FileUpload);
        if (path.StartsWith("/api/v1/files/", StringComparison.Ordinal))
            return (ClientDiagnosticCategory.FileTransfer, ClientDiagnosticOperation.FileCatalog);
        if (path == "/api/v1/server-info")
            return (ClientDiagnosticCategory.Http, ClientDiagnosticOperation.ServerInfo);
        if (path.StartsWith("/api/v1/auth/", StringComparison.Ordinal))
            return (ClientDiagnosticCategory.Http, ClientDiagnosticOperation.Authentication);
        if (path == "/api/v1/bootstrap")
            return (ClientDiagnosticCategory.Chat, ClientDiagnosticOperation.Bootstrap);
        if (path.EndsWith("/events", StringComparison.Ordinal))
            return (ClientDiagnosticCategory.Chat, ClientDiagnosticOperation.ChatReplay);
        if (path.Contains("/messages", StringComparison.Ordinal) && method == HttpMethod.Get)
            return (ClientDiagnosticCategory.Chat, ClientDiagnosticOperation.ChatHistory);
        return path.Contains("/messages", StringComparison.Ordinal)
            ? (ClientDiagnosticCategory.Chat, ClientDiagnosticOperation.ChatSend)
            : (ClientDiagnosticCategory.Http, ClientDiagnosticOperation.ServerApi);
    }

}
