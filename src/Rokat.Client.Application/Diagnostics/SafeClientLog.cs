using System.Diagnostics;
using System.Runtime.CompilerServices;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;
using Serilog;
using Serilog.Events;

namespace Rokat.Client.Application.Diagnostics;

/// <summary>Records failure identity, method frames and correlation without serializing untrusted exception text or remote error fields.</summary>
public static class SafeClientLog
{
    internal const string DirectMessageSyncTemplate =
        "Direct message sync {State} at {Stage} for server {InstanceId} profile {ProfileId}";

    internal const string DirectMessageDeliveryTemplate =
        "Direct message delivery {State}: acknowledged {Acknowledged} and skipped {Skipped} for server {InstanceId} profile {ProfileId}";

    internal const string DirectCallIceTemplate =
        "Direct call ICE candidates. Local={Local} Host={Host} AllowedHost={AllowedHost}";

    private static readonly ConditionalWeakTable<Exception, object> RecordedFailures = new();
    private static readonly object RecordedMarker = new();

    public static void WriteSafeFailure(this ILogger logger, Exception error, string operation,
        LogEventLevel level = LogEventLevel.Warning, Guid? instanceId = null, Guid? channelId = null,
        Guid? sessionId = null, string? stage = null, int? statusCode = null, string? requestId = null,
        string? failureCode = null, double? durationMilliseconds = null, Exception? diagnosticSourceException = null,
        long? count = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(error);
        if (!logger.IsEnabled(level) || (level >= LogEventLevel.Warning && !TryRecordFailure(error))) return;
        var api = error as AppApiException;
        var code = api is not null && Enum.IsDefined(api.Code) ? api.Code.ToString() : null;
        var cause = diagnosticSourceException ?? error;
        var frames = new StackTrace(cause, false).GetFrames().Take(24)
            .Select(DiagnosticMethodInfo.Create)
            .OfType<DiagnosticMethodInfo>()
            .Select(method => $"{method.DeclaringTypeName}.{method.Name}").ToArray();
        logger.Write(level,
            "Client failure {EventId}: {Operation}. ErrorType={ErrorType} ApiError={ApiError} HttpStatus={HttpStatus} RequestId={RequestId} InstanceId={InstanceId} ChannelId={ChannelId} SessionId={SessionId} HResult={HResult} Stage={Stage} FailureCode={FailureCode} DurationMs={DurationMs} Count={Count} Stack={@Stack}",
            Guid.NewGuid().ToString("N"), operation, cause.GetType().FullName, code, api?.StatusCode ?? statusCode,
            DiagnosticRequestId.Normalize(api?.RequestId) ?? DiagnosticRequestId.Normalize(requestId), instanceId,
            channelId, sessionId,
            $"0x{cause.HResult:X8}", SafeSymbol(stage), SafeSymbol(failureCode),
            durationMilliseconds is >= 0 and < double.PositiveInfinity ? durationMilliseconds : null,
            count is >= 0 ? count : null, frames);
    }

    private static bool TryRecordFailure(Exception error)
    {
        lock (RecordedMarker)
        {
            // A transport error can reach the desktop wrapped in an operation-specific exception.
            for (var cause = error; cause is not null; cause = cause.InnerException)
                if (RecordedFailures.TryGetValue(cause, out _))
                    return false;

            RecordedFailures.Add(error, RecordedMarker);
            return true;
        }
    }

    private static string? SafeSymbol(string? value) => value is { Length: > 0 and <= 128 } &&
                                                        value.All(character =>
                                                            char.IsAsciiLetterOrDigit(character) ||
                                                            character is '.' or '_' or '`')
        ? value
        : null;
}
