using System.Diagnostics;

namespace Rokat.Media.Audio;

public sealed record AudioCaptureDiagnostics(
    long FramesCaptured,
    long FramesDropped,
    double QueueMilliseconds,
    double OldestFrameAgeMilliseconds,
    long CallbackIntervals = 0,
    long LateCallbackIntervals = 0,
    double MaximumCallbackIntervalMilliseconds = 0,
    double MaximumCallbackLatenessMilliseconds = 0,
    double? LastCallbackAgeMilliseconds = null);

/// <summary>Exposes capture loss and queue age without retaining microphone samples.</summary>
public interface IAudioCaptureDiagnostics
{
    AudioCaptureDiagnostics GetCaptureDiagnostics();
}

public sealed record AudioProcessingTiming(
    long Count,
    long OverBudgetCount,
    double P95Milliseconds,
    double P99Milliseconds,
    double MaxMilliseconds);

public sealed record VoiceProcessingDiagnostics(
    AudioProcessingTiming Total,
    AudioProcessingTiming Echo,
    AudioProcessingTiming Noise,
    AudioProcessingTiming Enhancer,
    AudioProcessingTiming Gain,
    AudioProcessingFailure? Failure);

/// <summary>Provides bounded processing statistics and a safe reason for a neural-processing fallback.</summary>
public interface IVoiceProcessingDiagnostics
{
    VoiceProcessingDiagnostics GetProcessingDiagnostics();
}

public sealed record AudioPipelineDiagnostics(AudioCaptureDiagnostics? Capture, VoiceProcessingDiagnostics? Processing)
{
    public SpeechActivationState SpeechActivationState { get; init; }
    public AudioProcessingFailure? SpeechActivationFailure { get; init; }
}

/// <summary>Exposes the AEC-only stage to a local echo check before noise suppression and output gain.</summary>
public interface IVoiceEchoDiagnostics
{
    bool EchoCancellationEnabled { get; }
    bool TryCopyEchoCancelledSamples(Span<float> destination);
}

/// <summary>Keeps a fixed 512-block timing window; callers serialize access with their audio worker.</summary>
internal sealed class AudioProcessingBudget
{
    private const int WindowSize = 512;
    private readonly double[] _window = new double[WindowSize];
    private int _position;
    private int _windowCount;
    private long _count;
    private long _overBudget;
    private double _maximum;

    public void Observe(long started)
    {
        var milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (_windowCount < WindowSize) _windowCount++;
        _window[_position] = milliseconds;
        _position = (_position + 1) % WindowSize;
        _count++;
        if (milliseconds > 10) _overBudget++;
        _maximum = Math.Max(_maximum, milliseconds);
    }

    public AudioProcessingTiming GetSnapshot()
    {
        if (_windowCount == 0) return new AudioProcessingTiming(0, 0, 0, 0, 0);
        Span<double> sorted = stackalloc double[_windowCount];
        _window.AsSpan(0, _windowCount).CopyTo(sorted);
        sorted.Sort();
        return new AudioProcessingTiming(_count, _overBudget,
            sorted[(int)Math.Ceiling(_windowCount * 0.95) - 1],
            sorted[(int)Math.Ceiling(_windowCount * 0.99) - 1], _maximum);
    }
}
