using System.Buffers;
using System.Text;
using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Media.Diagnostics;
using Serilog.Events;
using Serilog.Formatting;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Persists a shareable projection of the client log alongside the regular local log.</summary>
internal sealed class ClientDiagnosticLog : ITextFormatter
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    internal const string FilePrefix = SafeClientDiagnosticLogs.FilePrefix;

    internal const string ConnectionRecoveryTemplate =
        "Connection {Operation} Stage={Stage} Reason={Reason} HttpStatus={HttpStatus} RequestId={RequestId} Attempt={Count} DurationMs={DurationMs}";

    internal const string ScreenKeyframeTemplate =
        "Screen keyframe {Action} Reason={Reason} RtpTime={RtpTime} CaptureRtpTime={CaptureRtpTime} PublisherSlot={PublisherSlot} " +
        "EncoderBackend={EncoderBackend} NativeStatus={NativeStatus}";
    private const string FailureTemplatePrefix = "Client failure {EventId}: {Operation}. ErrorType=";
    private const string CaptureTemplatePrefix = "Screen capture border: CaptureId={CaptureId}";
    private static readonly string[] VideoMeasurements =
        ["InputGapMs", "QueueMs", "BitmapCopyMs", "UIWaitMs", "UIBindingsMs", "DisplayGapMs", "Gen2Collections", "Width", "Height"];
    private static readonly string[] RestoreCounts = ["Connected", "PasswordRequired", "Failed"];
    private static readonly string[] DeliveryCounts = ["Acknowledged", "Skipped"];
    private static readonly string[] IceCandidateCounts = ["Host", "AllowedHost"];

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var template = logEvent.MessageTemplate.Text;
        var category = template switch
        {
            SafeClientLog.DirectMessageSyncTemplate => "directMessageSync",
            SafeClientLog.DirectMessageDeliveryTemplate => "directMessageDelivery",
            SafeClientLog.DirectCallIceTemplate => "directCallIce",
            ConnectionRecoveryTemplate => "connectionRecovery",
            ScreenKeyframeTemplate => "screenKeyframe",
            _ when template.StartsWith(FailureTemplatePrefix, StringComparison.Ordinal) => "clientFailure",
            _ when template.StartsWith(CaptureTemplatePrefix, StringComparison.Ordinal) => "screenCaptureBorder",
            "Screen GPU downscale unavailable; CPU scaling active. ErrorType={ErrorType} HResult={HResult}" =>
                "screenGpuFallback",
            "Local microphone preparation failed: {FailureCode} ({ErrorType})" => "microphonePreparation",
            "Microphone check failed: {FailureCode} ({ErrorType})" => "microphoneTest",
            "Media diagnostics resumed. InstanceId={InstanceId} ChannelId={ChannelId} Count={Count}" =>
                "mediaDiagnosticsResumed",
            "Saved server contexts restored. Connected={Connected} PasswordRequired={PasswordRequired} Failed={Failed}" =>
                "savedServerRestore",
            "Voice lifecycle changed. State={State} InstanceId={InstanceId} ChannelId={ChannelId} SessionId={SessionId} HasError={HasError}" =>
                "voiceState",
            _ when template.StartsWith("Video preview delay: Surface={Surface},", StringComparison.Ordinal) =>
                "videoPreviewDelay",
            _ => null
        };
        if (category is null && logEvent.Level < LogEventLevel.Warning) return;

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("timeUtc", logEvent.Timestamp.ToUniversalTime());
            json.WriteString("level", logEvent.Level.ToString());
            json.WriteString("category", category ?? "application");
            if (logEvent.Exception is { } exception)
            {
                json.WriteString("exceptionType", exception.GetType().FullName);
                json.WriteNumber("hresult", exception.HResult);
            }
            switch (category)
            {
                case "mediaDiagnosticsResumed":
                    if (logEvent.Properties.TryGetValue("Count", out var samplingFailures) &&
                        samplingFailures is ScalarValue { Value: long failedSamples and >= 0 })
                        json.WriteNumber("count", failedSamples);
                    break;
                case "directMessageSync":
                    WriteSymbol(json, logEvent, "state", "State");
                    WriteSymbol(json, logEvent, "stage", "Stage");
                    break;
                case "directMessageDelivery":
                    WriteSymbol(json, logEvent, "state", "State");
                    WriteMeasurements(json, logEvent, DeliveryCounts);
                    break;
                case "directCallIce":
                    if (logEvent.Properties.TryGetValue("Local", out var local) &&
                        local is ScalarValue { Value: bool isLocal })
                        json.WriteBoolean("local", isLocal);
                    if (logEvent.Properties.TryGetValue("PrivateAllowed", out var allowed) &&
                        allowed is ScalarValue { Value: bool privateAllowed })
                        json.WriteBoolean("privateAllowed", privateAllowed);
                    WriteMeasurements(json, logEvent, IceCandidateCounts);
                    break;
                case "connectionRecovery":
                    WriteSymbol(json, logEvent, "operation", "Operation");
                    WriteSymbol(json, logEvent, "stage", "Stage");
                    WriteSymbol(json, logEvent, "reason", "Reason");
                    WriteOperationMetrics(json, logEvent);
                    break;
                case "screenKeyframe":
                    if (ReadString(logEvent, "Action") is { } action &&
                        ScreenKeyframeDiagnostics.IsAllowedAction(action))
                        json.WriteString("action", action);
                    if (ReadString(logEvent, "Reason") is { } reason &&
                        ScreenKeyframeDiagnostics.IsAllowedReason(reason))
                        json.WriteString("reason", reason);
                    if (ReadString(logEvent, "EncoderBackend") is { } backend && ScreenKeyframeDiagnostics.IsAllowedBackend(backend))
                        json.WriteString("encoderBackend", backend);
                    if (logEvent.Properties.TryGetValue("NativeStatus", out var statusValue) &&
                        statusValue is ScalarValue { Value: int nativeStatus })
                        json.WriteNumber("nativeStatus", nativeStatus);
                    WriteUnsigned(json, logEvent, "rtpTime", "RtpTime");
                    WriteUnsigned(json, logEvent, "captureRtpTime", "CaptureRtpTime");
                    if (logEvent.Properties.TryGetValue("PublisherSlot", out var slot) &&
                        slot is ScalarValue { Value: int publisherSlot and >= 0 and <= 31 })
                        json.WriteNumber("publisherSlot", publisherSlot);
                    break;
                case "clientFailure":
                    WriteIdentifier(json, logEvent, "eventId", "EventId", 32);
                    WriteOperationMetrics(json, logEvent);
                    WriteSymbol(json, logEvent, "operation", "Operation", allowSpace: true);
                    WriteSymbol(json, logEvent, "apiError", "ApiError");
                    WriteSymbol(json, logEvent, "stage", "Stage");
                    WriteSymbol(json, logEvent, "failureCode", "FailureCode");
                    WriteSymbol(json, logEvent, "errorType", "ErrorType");
                    WriteHResult(json, logEvent);
                    if (logEvent.Properties.TryGetValue("Stack", out var frames) && frames is SequenceValue stack)
                    {
                        json.WriteStartArray("stack");
                        foreach (var frame in stack.Elements.Take(24).OfType<ScalarValue>())
                            if (frame.Value is string method && IsSymbol(method, 256))
                                json.WriteStringValue(method);
                        json.WriteEndArray();
                    }
                    break;
                case "screenCaptureBorder":
                    if (logEvent.Properties.TryGetValue("CaptureId", out var id) &&
                        id is ScalarValue { Value: Guid captureId })
                        json.WriteString("captureId", captureId);
                    WriteSymbol(json, logEvent, "sourceKind", "SourceKind");
                    WriteSymbol(json, logEvent, "stage", "Stage");
                    WriteSymbol(json, logEvent, "outcome", "Outcome");
                    WriteSymbol(json, logEvent, "accessStatus", "AccessStatus");
                    WriteSymbol(json, logEvent, "errorType", "ErrorType");
                    WriteHResult(json, logEvent);
                    break;
                case "screenGpuFallback":
                    WriteSymbol(json, logEvent, "errorType", "ErrorType");
                    WriteHResult(json, logEvent);
                    break;
                case "microphonePreparation":
                case "microphoneTest":
                    WriteSymbol(json, logEvent, "errorType", "ErrorType");
                    if (logEvent.Properties.TryGetValue("FailureCode", out var code) &&
                        code is ScalarValue { Value: Enum failure })
                        json.WriteString("failureCode", failure.ToString());
                    else
                        WriteSymbol(json, logEvent, "failureCode", "FailureCode");
                    break;
                case "savedServerRestore":
                    WriteMeasurements(json, logEvent, RestoreCounts);
                    break;
                case "voiceState":
                    if (logEvent.Properties.TryGetValue("State", out var state) &&
                        state is ScalarValue { Value: Enum voiceState })
                        json.WriteString("state", voiceState.ToString());
                    else
                        WriteSymbol(json, logEvent, "state", "State");
                    if (logEvent.Properties.TryGetValue("HasError", out var error) &&
                        error is ScalarValue { Value: bool hasError })
                        json.WriteBoolean("hasError", hasError);
                    break;
                case "videoPreviewDelay":
                    WriteMeasurements(json, logEvent, VideoMeasurements);
                    break;
            }
            json.WriteEndObject();
        }
        output.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    internal static Task<int> AddFilesAsync(System.IO.Compression.ZipArchive archive,
        CancellationToken cancellationToken) =>
        SafeClientDiagnosticLogs.AddFilesAsync(archive, DesktopDataDirectory.File("logs"), cancellationToken);

    private static string? ReadString(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var property) && property is ScalarValue { Value: string value }
            ? value : null;

    private static bool IsSymbol(string value, int maxLength, bool allowSpace = false) =>
        value.Length > 0 && value.Length <= maxLength && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '+' or '<' or '>' or '`' ||
            allowSpace && character == ' ');

    private static void WriteSymbol(Utf8JsonWriter json, LogEvent logEvent, string name, string property,
        bool allowSpace = false)
    {
        if (ReadString(logEvent, property) is { } value && IsSymbol(value, 128, allowSpace))
            json.WriteString(name, value);
    }

    private static void WriteOperationMetrics(Utf8JsonWriter json, LogEvent logEvent)
    {
        if (DiagnosticRequestId.Normalize(ReadString(logEvent, "RequestId")) is { } requestId)
            json.WriteString("requestId", requestId);
        if (logEvent.Properties.TryGetValue("HttpStatus", out var status) &&
            status is ScalarValue { Value: int httpStatus and >= 100 and <= 599 })
            json.WriteNumber("httpStatus", httpStatus);
        if (logEvent.Properties.TryGetValue("DurationMs", out var duration) &&
            duration is ScalarValue { Value: double elapsed } && double.IsFinite(elapsed) && elapsed >= 0)
            json.WriteNumber("durationMs", elapsed);
        if (logEvent.Properties.TryGetValue("Count", out var retryCount) &&
            retryCount is ScalarValue { Value: long count and >= 0 })
            json.WriteNumber("count", count);
    }

    private static void WriteIdentifier(Utf8JsonWriter json, LogEvent logEvent, string name, string property,
        int length)
    {
        if (ReadString(logEvent, property) is { } value && value.Length == length && value.All(Uri.IsHexDigit))
            json.WriteString(name, value);
    }

    private static void WriteHResult(Utf8JsonWriter json, LogEvent logEvent)
    {
        if (logEvent.Properties.TryGetValue("HResult", out var property) && property is ScalarValue { Value: int code })
            json.WriteNumber("hresult", code);
        else if (ReadString(logEvent, "HResult") is { } hex && IsHexHResult(hex))
            json.WriteString("hresult", hex);
    }

    private static void WriteUnsigned(Utf8JsonWriter json, LogEvent logEvent, string name, string property)
    {
        if (logEvent.Properties.TryGetValue(property, out var value) &&
            value is ScalarValue { Value: uint number })
            json.WriteNumber(name, number);
    }

    private static bool IsHexHResult(string? value) => value is { Length: 10 } &&
        value.StartsWith("0x", StringComparison.Ordinal) && value.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0;

    private static void WriteMeasurements(Utf8JsonWriter json, LogEvent logEvent, string[] measurements)
    {
        foreach (var name in measurements)
        {
            if (!logEvent.Properties.TryGetValue(name, out var property) || property is not ScalarValue scalar) continue;
            switch (scalar.Value)
            {
                case int count:
                    json.WriteNumber(name, count);
                    break;
                case double measurement when double.IsFinite(measurement):
                    json.WriteNumber(name, measurement);
                    break;
            }
        }
    }
}
