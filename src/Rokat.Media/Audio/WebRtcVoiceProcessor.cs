using Rokat.Media.Native.WebRtc;
using AudioFrame = Rokat.Media.Frames.AudioFrame;

namespace Rokat.Media.Audio;

/// <summary>
/// Processes microphone PCM through WebRTC APM using remote playback as the echo reference.
/// </summary>
public sealed class WebRtcVoiceProcessor : IDisposable
{
    private readonly Lock _sync = new();
    private readonly WebRtcApm _module;
    private readonly float[] _capture = new float[VoiceProcessorOptions.SamplesPerFrame];
    private readonly float[] _reverse = new float[VoiceProcessorOptions.SamplesPerFrame];
    private WebRtcProcessingSettings _settings;
    private int _disposed;

    public WebRtcVoiceProcessor(VoiceProcessorOptions? options = null)
    {
        options ??= new VoiceProcessorOptions();
        options.Validate();
        _settings = options.ProcessingSettings;
        _module = new WebRtcApm();
        try
        {
            ApplyConfiguration(_settings);
            _module.Reset();
        }
        catch
        {
            _module.Dispose();
            throw;
        }
    }

    /// <summary>Applies validated settings on the serialized audio worker while preserving the native module.</summary>
    public void SetSettings(WebRtcProcessingSettings settings)
    {
        settings.Validate();
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_settings == settings) return;
            ApplyConfiguration(settings);
            _settings = settings;
        }
    }

    public void ProcessMicrophone(AudioFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ThrowIfDisposed();
        ValidateFrame(frame, 1);

        lock (_sync)
        {
            ThrowIfDisposed();
            frame.Samples.Span.CopyTo(_capture);
            _module.Process(_capture, _settings.EchoDelayMilliseconds);
            _capture.AsSpan().CopyTo(frame.Samples.Span);
        }
    }

    public void AddPlaybackReference(AudioFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ThrowIfDisposed();
        ValidateFrame(frame, null);

        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_settings.EchoCancellationEnabled) return;
            CopyToMono(frame, _reverse);
            _module.AnalyzeReverse(_reverse);
        }
    }

    /// <summary>Clears the APM signal history while retaining the applied settings.</summary>
    internal void Reset()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _module.Reset();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        lock (_sync)
        {
            _module.Dispose();
        }
    }

    private static void ValidateFrame(AudioFrame frame, int? expectedChannels)
    {
        if (frame.SampleRate != VoiceProcessorOptions.SampleRate)
            throw new ArgumentException($"Audio frame sample rate must be {VoiceProcessorOptions.SampleRate} Hz.",
                nameof(frame));

        if (expectedChannels is { } channels && frame.Channels != channels)
            throw new ArgumentException("Microphone processing requires a mono frame.", nameof(frame));

        if (frame.Channels is not (1 or 2))
            throw new ArgumentException("APM accepts mono or stereo playback reference frames.", nameof(frame));

        if (frame.Samples.Length != VoiceProcessorOptions.SamplesPerFrame * frame.Channels)
            throw new ArgumentException("Audio frames must contain exactly one 10 ms block.", nameof(frame));
    }

    private void ApplyConfiguration(WebRtcProcessingSettings settings)
    {
        _module.Configure(settings.EchoCancellationEnabled, settings.NoiseSuppressionEnabled,
            (int)settings.NoiseSuppressionLevel, settings.AutomaticGainControlEnabled,
            settings.HighPassFilterEnabled, settings.PreAmplifierEnabled, settings.PreAmplifierGain);
    }

    private static void CopyToMono(AudioFrame frame, Span<float> destination)
    {
        var input = frame.Samples.Span;
        if (frame.Channels == 1)
        {
            input.CopyTo(destination);
            return;
        }

        for (var i = 0; i < destination.Length; i++)
        {
            var offset = i * 2;
            destination[i] = (input[offset] + input[offset + 1]) * 0.5f;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
    }
}
