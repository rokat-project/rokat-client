using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rokat.Media.Native.WebRtc;

/// <summary>Runs WebRTC's APM on fixed 48 kHz mono, 10 ms audio frames.</summary>
public sealed unsafe partial class WebRtcApm : IDisposable
{
    private const int SamplesPerFrame = 480;

    private nint _handle;

    public WebRtcApm()
    {
        _handle = NativeMethods.Create();
        if (_handle == 0)
        {
            throw new InvalidOperationException("Could not create a WebRTC APM instance.");
        }
    }

    /// <summary>Applies the APM processing options, including adaptive digital AGC2.</summary>
    public void Configure(
        bool echoCancellation,
        bool noiseSuppression,
        int noiseSuppressionLevel,
        bool automaticGainControl,
        bool highPassFilter,
        bool preAmplifier,
        float preAmplifierGain)
    {
        EnsureNotDisposed();
        if (noiseSuppressionLevel is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(noiseSuppressionLevel));
        }

        if (!float.IsFinite(preAmplifierGain) || preAmplifierGain is < 0.1f or > 10f)
        {
            throw new ArgumentOutOfRangeException(nameof(preAmplifierGain));
        }

        CheckResult(NativeMethods.Configure(
            _handle,
            echoCancellation ? 1 : 0,
            noiseSuppression ? 1 : 0,
            noiseSuppressionLevel,
            automaticGainControl ? 1 : 0,
            highPassFilter ? 1 : 0,
            preAmplifier ? 1 : 0,
            preAmplifierGain), "apply configuration");
    }

    /// <summary>Processes one in-place capture frame and applies the AEC render delay.</summary>
    public void Process(Span<float> samples, int echoDelayMilliseconds)
    {
        EnsureFrame(samples.Length, nameof(samples));
        if (echoDelayMilliseconds is < 0 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(echoDelayMilliseconds));
        }

        EnsureNotDisposed();
        fixed (float* frame = samples)
        {
            CheckResult(NativeMethods.Process(_handle, frame, echoDelayMilliseconds), "process microphone frame");
        }
    }

    /// <summary>Feeds one render frame to WebRTC's reverse stream for echo cancellation.</summary>
    public void AnalyzeReverse(ReadOnlySpan<float> samples)
    {
        EnsureFrame(samples.Length, nameof(samples));
        EnsureNotDisposed();
        fixed (float* frame = samples)
        {
            CheckResult(NativeMethods.AnalyzeReverse(_handle, frame), "process playback reference");
        }
    }

    /// <summary>Reinitializes the APM stream and clears its processing state.</summary>
    public void Reset()
    {
        EnsureNotDisposed();
        CheckResult(NativeMethods.Reset(_handle), "reset stream");
    }

    public void Dispose()
    {
        var handle = _handle;
        _handle = 0;
        if (handle != 0)
        {
            NativeMethods.Destroy(handle);
        }
    }

    private static void EnsureFrame(int length, string parameterName)
    {
        if (length != SamplesPerFrame)
        {
            throw new ArgumentException($"A WebRTC APM frame must contain exactly {SamplesPerFrame} samples.", parameterName);
        }
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
    }

    private static void CheckResult(int result, string operation)
    {
        if (result != 0)
        {
            throw new InvalidOperationException($"WebRTC APM failed to {operation}: native error {result}.");
        }
    }

    private static partial class NativeMethods
    {
        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_create")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint Create();

        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_destroy")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void Destroy(nint instance);

        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_configure")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int Configure(
            nint instance,
            int echoCancellation,
            int noiseSuppression,
            int noiseSuppressionLevel,
            int automaticGainControl,
            int highPassFilter,
            int preAmplifier,
            float preAmplifierGain);

        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_process")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int Process(nint instance, float* samples, int echoDelayMilliseconds);

        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_analyze_reverse")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int AnalyzeReverse(nint instance, float* samples);

        [LibraryImport("RokatWebRtcApm", EntryPoint = "rokat_apm_reset")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int Reset(nint instance);
    }
}
