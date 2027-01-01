namespace Rokat.Media.Diagnostics;

/// <summary>Publishes bounded diagnostics for screen keyframe requests and encoder decisions.</summary>
public static class ScreenKeyframeDiagnostics
{
    private static readonly HashSet<string> Actions =
    [
        with(StringComparer.Ordinal),
        "requested", "coalesced", "encoded", "pliSent", "pliFailed", "nativeEncodeFailure", "budgetRejected",
        "headroomUsed"
    ];

    private static readonly HashSet<string> Reasons =
    [
        with(StringComparer.Ordinal),
        "firstFrame", "demandResumed", "bitrateChanged", "geometryChanged", "encoderRateChanged", "nativeRecovery",
        "periodic", "encoderGenerated", "iceRestored", "packetGap", "incompleteFrame", "decodeRecovery",
        "recoveryRetry", "invalidMarker", "bridgeQueueRejected", "waitingForKeyframe", "pacerOversizedFrame",
        "pacerWaitingForKeyframe", "pacerQueueExpired", "transportUnavailable", "invalidPayload",
        "pacerPartialSend", "directRouteRestored", "invalidCapture", "conversionFailed",
        "backendUnavailable", "encodeSendFrameFailed", "encodePacketUnavailable",
        "encodePacketInvalid", "forcedKeyframeMissing", "encoderRetryExhausted", "encoderBackendRecovery",
        "unexpectedLayerCount", "missingMarker", "invalidFragment", "frameTooLarge",
        "remotePli", "frameSizeBudget", "frameSizeBudgetLowerFps", "frameSizeBudgetLowerResolution"
    ];

    /// <summary>Returns whether an action can be safely written to diagnostic logs.</summary>
    public static bool IsAllowedAction(string? action) => action is not null && Actions.Contains(action);

    /// <summary>Returns whether a reason can be safely written to diagnostic logs.</summary>
    public static bool IsAllowedReason(string? reason) => reason is not null && Reasons.Contains(reason);

    public static bool IsAllowedBackend(string? value) => value is "av1_nvenc" or "av1_amf" or "av1_mf" or
        "libaom-av1" or "h264_nvenc" or "h264_amf" or "h264_mf" or "libopenh264" or "unknown";

    /// <summary>Raised for a validated event. Subscribers must return quickly and must not throw.</summary>
    public static event Action<ScreenKeyframeDiagnostic>? DiagnosticRecorded;

    /// <summary>Records an allow-listed keyframe diagnostic without affecting media processing.</summary>
    public static void Record(string action, string reason, uint? rtpTime = null, int? publisherSlot = null,
        uint? captureRtpTime = null, string? encoderBackend = null, int? nativeStatus = null)
    {
        if (!IsAllowedAction(action) || !IsAllowedReason(reason) || publisherSlot is < 0 or > 31) return;

        var handlers = DiagnosticRecorded;
        if (handlers is null) return;
        var diagnostic = new ScreenKeyframeDiagnostic(action, reason, rtpTime, publisherSlot, captureRtpTime,
            IsAllowedBackend(encoderBackend) ? encoderBackend : null, nativeStatus);

        foreach (var handler in handlers.GetInvocationList().Cast<Action<ScreenKeyframeDiagnostic>>())
        {
            try
            {
                handler(diagnostic);
            }
            catch (Exception)
            {
                // Diagnostics must never change media behavior.
            }
        }
    }
}

/// <summary>Safe, bounded keyframe event fields for local logs and exported diagnostics.</summary>
public sealed record ScreenKeyframeDiagnostic(
    string Action,
    string Reason,
    uint? RtpTime,
    int? PublisherSlot,
    uint? CaptureRtpTime,
    string? EncoderBackend,
    int? NativeStatus);
