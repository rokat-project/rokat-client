namespace Rokat.Media.Audio;

public enum MicrophoneTestFailureCode
{
    CaptureUnavailable,
    CaptureAccessDenied,
    CaptureEnded,
    PlaybackUnavailable,
    ProcessingUnavailable,
    SpeechDetectionUnavailable,
    PlaybackReferenceUnavailable,
    StartTimeout,
    Unknown
}

/// <summary>Identifies the failed local audio stage without exposing exception text in the interface.</summary>
public sealed class MicrophoneTestException(MicrophoneTestFailureCode code, Exception? inner = null)
    : Exception($"Local microphone check failed: {code}.", inner)
{
    public MicrophoneTestFailureCode Code { get; } = code;

    public static MicrophoneTestException Classify(Exception error,
        MicrophoneTestFailureCode fallbackCode = MicrophoneTestFailureCode.Unknown)
    {
        return error switch
        {
            MicrophoneTestException known => known,
            TimeoutException => new MicrophoneTestException(MicrophoneTestFailureCode.StartTimeout, error),
            UnauthorizedAccessException when fallbackCode == MicrophoneTestFailureCode.CaptureUnavailable =>
                new MicrophoneTestException(MicrophoneTestFailureCode.CaptureAccessDenied, error),
            _ => new MicrophoneTestException(fallbackCode, error)
        };
    }
}
