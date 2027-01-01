using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>
/// Combines WebRTC echo cancellation, optional DPDFNet2 FP32 suppression and gain control with aligned path transitions.
/// </summary>
public sealed class DpdfNetVoiceProcessor : IVoiceProcessor, IVoiceNoiseSuppressionControl,
    IVoiceProcessingDiagnostics, IVoiceEchoDiagnostics, IVoiceProcessingLatencyControl
{
    private const int TransitionSamples = 240;
    private readonly Lock _sync = new();
    private readonly WebRtcVoiceProcessor _echo;
    private readonly WebRtcVoiceProcessor _noise;
    private readonly WebRtcVoiceProcessor _gain;
    private ProcessingRequest _request;
    private WebRtcProcessingSettings? _appliedSettings;
    private readonly DpdfNetPreparation _preparation = new();
    private readonly float[] _neuralSamples = new float[DpdfNetNoiseSuppressor.CaptureSamples];
    private readonly float[] _dryDelay = new float[DpdfNetNoiseSuppressor.LatencySamples];
    private readonly float[] _echoCancelled = new float[AudioBlockNormalizer.SamplesPerBlock];
    private readonly AudioProcessingBudget _totalBudget = new();
    private readonly AudioProcessingBudget _echoBudget = new();
    private readonly AudioProcessingBudget _noiseBudget = new();
    private readonly AudioProcessingBudget _enhancerBudget = new();
    private readonly AudioProcessingBudget _gainBudget = new();
    private bool _hasEchoSamples;
    private DpdfNetNoiseSuppressor? _neural;
    private int _streamVersion;
    private int _appliedStreamVersion = -1;
    private int _state;
    private int _disposed;
    private int _dryPosition;
    private int _warmupRemaining;
    private bool _neuralRunning;
    private float _alignmentMix;
    private int _fixedMicrophoneLatency;
    private int _microphoneLatencySamples;
    private float _neuralMix;
    private double _previousBlockEnergy;
    private int _previousBlockSamples;

    private sealed record ProcessingRequest(
        WebRtcProcessingSettings WebRtc,
        bool DpdfNet,
        double AttenuationLimitDb = 12);

    public DpdfNetVoiceProcessor(VoiceProcessorOptions? options = null)
    {
        options ??= new VoiceProcessorOptions();
        options.Validate();
        _request = new ProcessingRequest(options.ProcessingSettings, false);
        _echo = new WebRtcVoiceProcessor(options with { WebRtc = EchoSettings(_request.WebRtc) });
        try
        {
            _noise = new WebRtcVoiceProcessor(options with { WebRtc = NoiseSettings(_request.WebRtc) });
            try
            {
                _gain = new WebRtcVoiceProcessor(options with { WebRtc = GainSettings(_request.WebRtc) });
            }
            catch
            {
                _noise.Dispose();
                throw;
            }
        }
        catch
        {
            _echo.Dispose();
            throw;
        }
    }

    public event EventHandler? NoiseSuppressionChanged;
    public event EventHandler? PlaybackReferenceRequirementChanged;
    public bool RequiresPlaybackReference => Volatile.Read(ref _request).WebRtc.EchoCancellationEnabled;
    public VoiceNoiseSuppressionState NoiseSuppressionState => (VoiceNoiseSuppressionState)Volatile.Read(ref _state);
    public bool EchoCancellationEnabled => _appliedSettings?.EchoCancellationEnabled == true;
    public int MicrophoneLatencySamples => Volatile.Read(ref _microphoneLatencySamples);

    /// <summary>Keeps dry and neural output at the same delay so a shared speech lookahead never changes during warmup or fallback.</summary>
    public void SetFixedMicrophoneLatency(bool enabled)
    {
        Volatile.Write(ref _fixedMicrophoneLatency, enabled ? 1 : 0);
    }

    public VoiceProcessingDiagnostics GetProcessingDiagnostics()
    {
        lock (_sync)
        {
            return new VoiceProcessingDiagnostics(_totalBudget.GetSnapshot(), _echoBudget.GetSnapshot(),
                _noiseBudget.GetSnapshot(),
                _enhancerBudget.GetSnapshot(), _gainBudget.GetSnapshot(), _preparation.Failure);
        }
    }

    public bool TryCopyEchoCancelledSamples(Span<float> destination)
    {
        if (destination.Length != _echoCancelled.Length)
            throw new ArgumentException("The echo check requires a 10 ms mono block.", nameof(destination));
        if (!_hasEchoSamples) return false;
        _echoCancelled.CopyTo(destination);
        return EchoCancellationEnabled;
    }

    public void SetWebRtcSettings(WebRtcProcessingSettings settings)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        settings.Validate();
        ProcessingRequest previous;
        ProcessingRequest next;
        do
        {
            previous = Volatile.Read(ref _request);
            next = previous with { WebRtc = settings, DpdfNet = previous.DpdfNet && !settings.NoiseSuppressionEnabled };
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _request, next, previous), previous));

        if (previous.DpdfNet != next.DpdfNet)
            SetState(VoiceNoiseSuppressionState.Disabled);
        // Subscribers only change reference demand. Never call them under the DSP/native locks.
        if (previous.WebRtc.EchoCancellationEnabled != settings.EchoCancellationEnabled)
            PlaybackReferenceRequirementChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetDpdfNetEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ProcessingRequest previous;
        ProcessingRequest next;
        do
        {
            previous = Volatile.Read(ref _request);
            next = previous with { WebRtc = previous.WebRtc.WithExclusiveNoiseSuppression(enabled), DpdfNet = enabled };
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _request, next, previous), previous));

        if (previous.DpdfNet == enabled) return;
        SetState(enabled ? VoiceNoiseSuppressionState.Pending : VoiceNoiseSuppressionState.Disabled);
        if (enabled) _preparation.Request();
    }

    /// <summary>Applies the user's suppression limit on the audio worker without resetting recurrent state.</summary>
    public void SetDpdfNetAttenuationLimit(double decibels)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!double.IsFinite(decibels) || decibels is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(decibels));
        ProcessingRequest previous;
        ProcessingRequest next;
        do
        {
            previous = Volatile.Read(ref _request);
            if (previous.AttenuationLimitDb.Equals(decibels)) return;
            next = previous with { AttenuationLimitDb = decibels };
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _request, next, previous), previous));
    }

    public void ResetMicrophoneStream()
    {
        Interlocked.Increment(ref _streamVersion);
        if (!Volatile.Read(ref _request).DpdfNet) return;

        SetState(VoiceNoiseSuppressionState.Pending);
        _preparation.Request();
    }

    public float ProcessMicrophone(AudioFrame frame)
    {
        var totalStarted = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                var (settings, requested, attenuationLimitDb) = Volatile.Read(ref _request);
                var fixedLatency = Volatile.Read(ref _fixedMicrophoneLatency) != 0;
                var version = Volatile.Read(ref _streamVersion);
                if (_appliedStreamVersion != version)
                {
                    if (_appliedStreamVersion >= 0) _gain.Reset();
                    _appliedStreamVersion = version;
                    Array.Clear(_dryDelay);
                    _dryPosition = 0;
                    _alignmentMix = fixedLatency ? 1 : 0;
                    _neuralMix = 0;
                    _neuralRunning = false;
                    _previousBlockEnergy = 0;
                    _previousBlockSamples = 0;
                    _hasEchoSamples = false;
                }

                var prepared = _preparation.TakeReady(out var unavailable);
                if (prepared is not null) _neural = prepared;
                ApplyStages(settings);
                var stageStarted = Stopwatch.GetTimestamp();
                try
                {
                    _echo.ProcessMicrophone(frame);
                }
                finally
                {
                    _echoBudget.Observe(stageStarted);
                }

                frame.Samples.Span.CopyTo(_echoCancelled);
                _hasEchoSamples = true;
                // Finish the neural fade-out on unfiltered PCM before starting WebRTC NS.
                // This also keeps transitions exclusive, not just the requested settings.
                if (settings.NoiseSuppressionEnabled && !requested && _neuralMix == 0)
                {
                    stageStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        _noise.ProcessMicrophone(frame);
                    }
                    finally
                    {
                        _noiseBudget.Observe(stageStarted);
                    }
                }

                var samples = frame.Samples.Span;
                var runNeural = _neural is not null && (requested || _neuralMix > 0);
                if (runNeural)
                {
                    if (!_neuralRunning)
                    {
                        _neural!.Reset();
                        _warmupRemaining = DpdfNetNoiseSuppressor.LatencySamples;
                        _neuralRunning = true;
                    }

                    samples.CopyTo(_neuralSamples);
                    try
                    {
                        stageStarted = Stopwatch.GetTimestamp();
                        try
                        {
                            _neural!.SetAttenuationLimitDb(attenuationLimitDb);
                            _neural.Process(_neuralSamples);
                        }
                        finally
                        {
                            _enhancerBudget.Observe(stageStarted);
                        }
                    }
                    catch (Exception error) when (error is OnnxRuntimeException or IOException or InvalidDataException
                                                      or UnauthorizedAccessException
                                                      or DllNotFoundException or BadImageFormatException
                                                      or EntryPointNotFoundException or TypeInitializationException)
                    {
                        _neural?.Dispose();
                        _neural = null;
                        _preparation.MarkFailed(error);
                        unavailable = true;
                        runNeural = false;
                        _neuralRunning = false;
                    }
                }

                // Speech activation shares this delay with its own lookahead. Keep it stable
                // even before the model is ready or when neural suppression is disabled.
                if (fixedLatency) _alignmentMix = 1;
                for (var i = 0; i < samples.Length; i++)
                {
                    var direct = samples[i];
                    var aligned = _dryDelay[_dryPosition];
                    _dryDelay[_dryPosition] = direct;
                    _dryPosition = (_dryPosition + 1) % _dryDelay.Length;
                    var ready = runNeural && _warmupRemaining == 0;
                    if (runNeural && _warmupRemaining > 0) _warmupRemaining--;
                    // Fade into aligned dry audio before admitting the primed neural output.
                    // On disable, retire neural output first, then fade back to the current input.
                    // Without shared lookahead, ordinary bypass still has no added delay.
                    var alignTarget = fixedLatency || (requested && ready) || _neuralMix > 0 ? 1f : 0f;
                    _alignmentMix = MoveMix(_alignmentMix, alignTarget);
                    var neuralTarget = requested && ready && _alignmentMix >= 1 ? 1f : 0f;
                    _neuralMix = MoveMix(_neuralMix, neuralTarget);
                    var dry = _alignmentMix == 0 ? direct : direct * (1 - _alignmentMix) + aligned * _alignmentMix;
                    samples[i] = ready ? dry * (1 - _neuralMix) + _neuralSamples[i] * _neuralMix : dry;
                }

                Volatile.Write(ref _microphoneLatencySamples,
                    _alignmentMix >= 1 ? DpdfNetNoiseSuppressor.LatencySamples : 0);
                if (!requested && _neuralMix == 0) _neuralRunning = false;
                SetState(!requested ? VoiceNoiseSuppressionState.Disabled
                    : unavailable ? VoiceNoiseSuppressionState.Unavailable
                    : runNeural && _warmupRemaining == 0 && _neuralMix >= 1 ? VoiceNoiseSuppressionState.Active
                    : VoiceNoiseSuppressionState.Pending);
                var activationRms = MeasureActivationRms(samples);
                if (!settings.AutomaticGainControlEnabled) return activationRms;

                stageStarted = Stopwatch.GetTimestamp();
                try
                {
                    _gain.ProcessMicrophone(frame);
                }
                finally
                {
                    _gainBudget.Observe(stageStarted);
                }

                return activationRms;
            }
            finally
            {
                _totalBudget.Observe(totalStarted);
            }
        }
    }

    private static float MoveMix(float value, float target)
    {
        return target > value
            ? Math.Min(target, value + 1f / TransitionSamples)
            : Math.Max(target, value - 1f / TransitionSamples);
    }

    private float MeasureActivationRms(ReadOnlySpan<float> samples)
    {
        // The APM path processes 10 ms mono blocks. Retaining only the previous
        // block's energy yields a trailing 20 ms window without delaying any PCM.
        var energy = 0d;
        foreach (var sample in samples)
            if (float.IsFinite(sample))
                energy += (double)sample * sample;
        var count = samples.Length + _previousBlockSamples;
        var rms = count == 0 ? 0 : Math.Sqrt((energy + _previousBlockEnergy) / count);
        _previousBlockEnergy = energy;
        _previousBlockSamples = samples.Length;
        return (float)rms;
    }

    public void AddPlaybackReference(AudioFrame frame)
    {
        if (RequiresPlaybackReference) _echo.AddPlaybackReference(frame);
    }

    public void ResetPlaybackReference() => _echo.Reset();

    private void ApplyStages(WebRtcProcessingSettings settings)
    {
        if (_appliedSettings == settings) return;
        _echo.SetSettings(EchoSettings(settings));
        _noise.SetSettings(NoiseSettings(settings));
        _gain.SetSettings(GainSettings(settings));
        _appliedSettings = settings;
    }

    private static WebRtcProcessingSettings EchoSettings(WebRtcProcessingSettings settings)
    {
        return settings with
        {
            NoiseSuppressionEnabled = false,
            NoiseSuppressionLevel = VoiceNoiseSuppressionLevel.Low,
            AutomaticGainControlEnabled = false
        };
    }

    private static WebRtcProcessingSettings NoiseSettings(WebRtcProcessingSettings settings)
    {
        return settings with
        {
            EchoCancellationEnabled = false,
            HighPassFilterEnabled = false,
            PreAmplifierEnabled = false,
            EchoDelayMilliseconds = 0,
            PreAmplifierGain = 1,
            AutomaticGainControlEnabled = false
        };
    }

    private static WebRtcProcessingSettings GainSettings(WebRtcProcessingSettings settings)
    {
        return settings with
        {
            EchoCancellationEnabled = false,
            HighPassFilterEnabled = false,
            PreAmplifierEnabled = false,
            EchoDelayMilliseconds = 0,
            PreAmplifierGain = 1,
            NoiseSuppressionEnabled = false,
            NoiseSuppressionLevel = VoiceNoiseSuppressionLevel.Low
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_sync)
        {
            try
            {
                _preparation.Dispose();
            }
            finally
            {
                try
                {
                    _neural?.Dispose();
                }
                finally
                {
                    try
                    {
                        _gain.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            _noise.Dispose();
                        }
                        finally
                        {
                            _echo.Dispose();
                        }
                    }
                }
            }
        }
    }

    private void SetState(VoiceNoiseSuppressionState state)
    {
        if (Interlocked.Exchange(ref _state, (int)state) != (int)state)
            NoiseSuppressionChanged?.Invoke(this, EventArgs.Empty);
    }
}
