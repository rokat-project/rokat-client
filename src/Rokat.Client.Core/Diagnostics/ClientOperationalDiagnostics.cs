using System.Net.Sockets;
using System.Net.WebSockets;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Diagnostics;

/// <summary>Publishes bounded, privacy-safe operational facts from client transports.</summary>
public static class ClientOperationalDiagnostics
{
    private static Uri? _lastServerOrigin;

    /// <summary>Raised synchronously after a diagnostic is recorded. Handlers should return immediately.</summary>
    public static event Action<ClientOperationalDiagnostic>? DiagnosticRecorded;

    /// <summary>Gets the authority of the most recent valid Rokat server operation.</summary>
    public static Uri? LastServerOrigin => Volatile.Read(ref _lastServerOrigin);

    /// <summary>Records a diagnostic while isolating transport callers from subscriber failures.</summary>
    public static void Record(ClientOperationalDiagnostic diagnostic)
    {
        var handlers = DiagnosticRecorded;
        if (handlers is null) return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action<ClientOperationalDiagnostic>>())
        {
            try
            {
                handler(diagnostic);
            }
            catch (Exception)
            {
                // Diagnostics must never change application operation behavior.
            }
        }
    }

    /// <summary>Records a connection transition using fixed stage names and safe failure metadata.</summary>
    public static void RecordConnection(ClientDiagnosticOperation operation, string stage, string reason,
        int? statusCode = null, string? requestId = null, long? attempt = null, double? durationMilliseconds = null) =>
        Record(new ClientOperationalDiagnostic(DateTimeOffset.UtcNow, ClientDiagnosticCategory.Realtime, operation,
            DurationMilliseconds: durationMilliseconds, StatusCode: statusCode,
            Error: operation == ClientDiagnosticOperation.RealtimeDisconnected
                ? ClientDiagnosticError.Unreachable
                : null,
            RequestId: requestId, Count: attempt,
            Stage: stage, Reason: reason));

    /// <summary>Describes a transport error without inspecting its message, URL or response body.</summary>
    public static string ConnectionFailureReason(Exception exception)
    {
        var cause = exception.GetBaseException();
        return cause switch
        {
            AppApiException api => ApiErrorCodes.IsKnown(api.ServerCode) ? api.ServerCode! : api.Code.ToString(),
            SocketException socket => socket.SocketErrorCode.ToString(),
            WebSocketException webSocket => webSocket.WebSocketErrorCode.ToString(),
            HttpRequestException http => http.HttpRequestError.ToString(),
            _ => cause.GetType().Name
        };
    }

    /// <summary>Stores only a validated HTTP authority, without path, query, credentials or fragment.</summary>
    public static void SetLastServerOrigin(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address)) return;

        var authority = new Uri(address.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
        Volatile.Write(ref _lastServerOrigin, authority);
    }
}

/// <summary>Fixed categories and numeric metadata for a client operational diagnostic.</summary>
public sealed record ClientOperationalDiagnostic(
    DateTimeOffset CapturedAtUtc,
    ClientDiagnosticCategory Category,
    ClientDiagnosticOperation Operation,
    double? DurationMilliseconds = null,
    int? StatusCode = null,
    ClientDiagnosticError? Error = null,
    string? RequestId = null,
    long? Count = null,
    string? ServerError = null,
    int? Pending = null,
    string? Stage = null,
    string? Reason = null);

public enum ClientDiagnosticCategory
{
    Http,
    Realtime,
    Chat,
    FileTransfer
}

public enum ClientDiagnosticOperation
{
    ServerApi,
    ServerInfo,
    Authentication,
    Bootstrap,
    ChatHistory,
    ChatSend,
    ChatReplay,
    RealtimeConnect,
    RealtimeDisconnected,
    RealtimeCommand,
    FileCatalog,
    FileUpload,
    FileUploadCreate,
    FileUploadOffset,
    FileUploadChunk,
    // Keep the numeric codes stable after retiring the separate TUS cancellation operation.
    FileDownload = 16,
    RealtimeRecovery
}

public enum ClientDiagnosticError
{
    Unreachable,
    Timeout,
    InvalidAddress,
    InvalidResponse,
    RequestFailed,
    RateLimited,
    Cancelled,
    Unexpected
}
