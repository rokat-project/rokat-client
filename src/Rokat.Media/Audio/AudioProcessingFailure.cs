using Microsoft.ML.OnnxRuntime;

namespace Rokat.Media.Audio;

public enum AudioProcessingFailureCode
{
    MissingModel,
    InvalidModel,
    NativeRuntimeUnavailable,
    AccessDenied,
    InferenceFailed,
    PreparationFailed
}

public enum AudioProcessingFailureStage
{
    Preparation,
    Enhancer,
    SpeechActivation
}

/// <summary>Classifies processing failures without exposing paths, exception messages or captured audio.</summary>
public sealed record AudioProcessingFailure(AudioProcessingFailureCode Code, AudioProcessingFailureStage Stage)
{
    public static AudioProcessingFailure FromException(Exception error, AudioProcessingFailureStage stage)
    {
        while (error is TypeInitializationException { InnerException: { } inner }) error = inner;
        var code = error switch
        {
            FileNotFoundException or DirectoryNotFoundException => AudioProcessingFailureCode.MissingModel,
            InvalidDataException => AudioProcessingFailureCode.InvalidModel,
            DllNotFoundException or BadImageFormatException or EntryPointNotFoundException =>
                AudioProcessingFailureCode.NativeRuntimeUnavailable,
            UnauthorizedAccessException => AudioProcessingFailureCode.AccessDenied,
            OnnxRuntimeException => stage == AudioProcessingFailureStage.Preparation
                ? AudioProcessingFailureCode.InvalidModel
                : AudioProcessingFailureCode.InferenceFailed,
            _ => stage == AudioProcessingFailureStage.Preparation
                ? AudioProcessingFailureCode.PreparationFailed
                : AudioProcessingFailureCode.InferenceFailed
        };
        return new AudioProcessingFailure(code, stage);
    }
}
