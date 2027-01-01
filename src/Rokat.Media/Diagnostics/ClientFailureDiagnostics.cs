namespace Rokat.Media.Diagnostics;

/// <summary>Forwards client failures and safe context to the desktop diagnostic logging boundary.</summary>
public static class ClientFailureDiagnostics
{
    /// <summary>Raised synchronously for a failure. Subscribers should return immediately.</summary>
    public static event Action<ClientFailureDiagnostic>? FailureRecorded;

    /// <summary>Publishes a failure while preventing diagnostic subscribers from affecting the operation.</summary>
    public static void Record(Exception exception, string operation,
        ClientFailureLevel level = ClientFailureLevel.Warning, Guid? instanceId = null, Guid? channelId = null,
        Guid? sessionId = null, string? stage = null, int? statusCode = null, string? requestId = null,
        string? failureCode = null, double? durationMilliseconds = null,
        Exception? diagnosticSourceException = null, long? count = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var handlers = FailureRecorded;
        if (handlers is null) return;

        var diagnostic = new ClientFailureDiagnostic(exception, operation, level, instanceId, channelId, sessionId,
            stage, statusCode, DiagnosticRequestId.Normalize(requestId), failureCode, durationMilliseconds,
            diagnosticSourceException, count);
        foreach (var handler in handlers.GetInvocationList().Cast<Action<ClientFailureDiagnostic>>())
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
}

/// <summary>In-process failure data for a sink that projects errors through the client's safe logger.</summary>
public sealed record ClientFailureDiagnostic(
    Exception Exception,
    string Operation,
    ClientFailureLevel Level,
    Guid? InstanceId,
    Guid? ChannelId,
    Guid? SessionId,
    string? Stage,
    int? StatusCode,
    string? RequestId,
    string? FailureCode,
    double? DurationMilliseconds,
    Exception? DiagnosticSourceException,
    long? Count);

/// <summary>Severity for a client failure diagnostic.</summary>
public enum ClientFailureLevel
{
    Information,
    Warning,
    Error
}
