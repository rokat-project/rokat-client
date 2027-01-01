using System.Buffers;
using System.Diagnostics;
using Rokat.Media.Capture;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>
/// Processes local microphone monitoring and acoustic echo checks using a playback reference.
/// </summary>
public sealed class MicrophoneTestSession(
    IMicrophoneCapture microphone,
    IVoiceProcessor processor,
    IAudioPlaybackMixer playback) : IAsyncDisposable
{
    private const string TrackId = "microphone-check";
    private const string EchoTrackId = "microphone-echo-check";

    private readonly IAudioRenderReferenceSource _render = playback as IAudioRenderReferenceSource
                                                           ?? throw new ArgumentException(
                                                               "Microphone checks require the actual playback reference.",
                                                               nameof(playback));

    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _stopSync = new();
    private bool _stopDisposed;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _worker;
    private Exception? _failure;
    private float _microphoneGain = 1;
    private MicrophoneActivationSettings _microphoneActivation = new();
    private float _inputLevel;
    private float _outputLevel;
    private float _inputPeak;
    private float _outputPeak;
    private long _inputPeakTime;
    private long _outputPeakTime;
    private long _inputClipTime;
    private long _outputClipTime;
    private int _monitorEnabled;
    private int _monitorOriginal;
    private long _levelTime;
    private int _running;
    private int _disposed;
    private WebRtcProcessingSettings _webRtcSettings = new();
    private int _speechActivationState;

    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public Exception? Failure => Volatile.Read(ref _failure);

    public SpeechActivationState SpeechActivationState =>
        (SpeechActivationState)Volatile.Read(ref _speechActivationState);

    public double InputPeakLevel => Recent(Interlocked.Read(ref _inputPeakTime), 1_500)
        ? MeterLevel(Volatile.Read(ref _inputPeak))
        : InputLevel;

    public double OutputPeakLevel => Recent(Interlocked.Read(ref _outputPeakTime), 1_500)
        ? MeterLevel(Volatile.Read(ref _outputPeak))
        : OutputLevel;

    public bool InputClipped => Recent(Interlocked.Read(ref _inputClipTime), 2_000);
    public bool OutputClipped => Recent(Interlocked.Read(ref _outputClipTime), 2_000);

    public VoiceNoiseSuppressionState NoiseSuppressionState =>
        (processor as IVoiceNoiseSuppressionControl)?.NoiseSuppressionState ?? VoiceNoiseSuppressionState.Disabled;

    public double InputLevel => Stopwatch.GetElapsedTime(Interlocked.Read(ref _levelTime)).TotalMilliseconds > 250
        ? 0
        : Volatile.Read(ref _inputLevel);

    private float _inputRms, _outputRms;
    private int _speechSinceChartSample;

    public bool TakeSpeechActivity()
    {
        return Interlocked.Exchange(ref _speechSinceChartSample, 0) != 0;
    }

    public double? InputDbfs =>
        Recent(Interlocked.Read(ref _levelTime), 250) ? Dbfs(Volatile.Read(ref _inputRms)) : null;

    public double? OutputDbfs =>
        Recent(Interlocked.Read(ref _levelTime), 250) ? Dbfs(Volatile.Read(ref _outputRms)) : null;

    private static double Dbfs(float rms)
    {
        return rms > 0 ? Math.Clamp(20 * Math.Log10(rms), -80, 0) : -80;
    }

    public double OutputLevel => Stopwatch.GetElapsedTime(Interlocked.Read(ref _levelTime)).TotalMilliseconds > 250
        ? 0
        : Volatile.Read(ref _outputLevel);

    public MicrophoneEchoDiagnostics EchoDiagnostics { get; } = new();

    public void StartEchoCheck()
    {
        EchoDiagnostics.Start(Volatile.Read(ref _webRtcSettings).EchoCancellationEnabled);
    }

    public void CancelEchoCheck()
    {
        EchoDiagnostics.Cancel();
    }

    public void SetMonitoring(bool enabled, bool original)
    {
        Volatile.Write(ref _monitorEnabled, enabled ? 1 : 0);
        Volatile.Write(ref _monitorOriginal, original ? 1 : 0);
    }

    public void SetDpdfNetEnabled(bool enabled)
    {
        (processor as IVoiceNoiseSuppressionControl)?.SetDpdfNetEnabled(enabled);
    }

    public void SetDpdfNetAttenuationLimit(double decibels)
    {
        (processor as IVoiceNoiseSuppressionControl)?.SetDpdfNetAttenuationLimit(decibels);
    }

    public void SetWebRtcSettings(WebRtcProcessingSettings settings)
    {
        settings.Validate();
        Volatile.Write(ref _webRtcSettings, settings);
        (processor as IVoiceNoiseSuppressionControl)?.SetWebRtcSettings(settings);
    }

    public void SetMicrophoneGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(gain));
        Volatile.Write(ref _microphoneGain, gain);
    }

    public void SetOutputGain(float gain)
    {
        (playback as IAudioOutputVolumeControl)?.SetOutputGain(gain);
    }

    public void SetMicrophoneActivation(MicrophoneActivationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        Volatile.Write(ref _microphoneActivation, settings);
    }

    public async Task StartAsync(string inputId, string? outputId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_worker is not null) throw new InvalidOperationException("The microphone test is already started.");
        _worker = Task.Run(() => RunAsync(inputId, outputId), CancellationToken.None);
        try
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Cancel();
            await _worker.ConfigureAwait(false);
            if (error is TimeoutException) throw MicrophoneTestException.Classify(error);
            throw;
        }
    }

    public void Cancel()
    {
        lock (_stopSync)
        {
            if (!_stopDisposed)
                _stop.Cancel();
        }
    }

    private async Task RunAsync(string inputId, string? outputId)
    {
        var delayed = new Queue<AudioFrame>(16);
        AudioRenderReferencePump? reference = null;
        var failedStage = MicrophoneTestFailureCode.PlaybackUnavailable;
        try
        {
            await playback.StartAsync(outputId, _stop.Token).ConfigureAwait(false);
            failedStage = MicrophoneTestFailureCode.SpeechDetectionUnavailable;
            using var speechDetector = new MicrophoneSpeechDetector();
            using var processing =
                new MicrophoneBlockProcessor(processor,
                    state => Volatile.Write(ref _speechActivationState, (int)state));
            await processing.PrepareAsync(_stop.Token).ConfigureAwait(false);
            failedStage = MicrophoneTestFailureCode.ProcessingUnavailable;
            if (processor is IVoiceNoiseSuppressionControl control) control.ResetMicrophoneStream();
            reference = new AudioRenderReferencePump(_render, processor, OnReferenceFailed, true,
                EchoDiagnostics.ObservePlayback, _stop.Token);
            reference.SetMicrophonePrepared(true);
            var normalizer = new AudioBlockNormalizer();
            var originalSamples = new float[480];
            var rawSamples = new float[480];
            var wasEchoRunning = false;
            WebRtcProcessingSettings? appliedTestSettings = null;
            var appliedEchoMode = false;
            // Match the complete processing delay, including the limiter and optional speech lookahead.
            var originalDelay = new float[48_000 * MicrophoneActivationGate.SpeechLookaheadMilliseconds / 1_000];
            var originalDelayPosition = 0;
            failedStage = MicrophoneTestFailureCode.CaptureUnavailable;
            await foreach (var input in microphone.CaptureAsync(inputId, _stop.Token).ConfigureAwait(false))
            {
                IReadOnlyList<AudioFrame> blocks;
                try
                {
                    blocks = normalizer.Append(input);
                }
                finally
                {
                    input.Dispose();
                }

                if (normalizer.HadDiscontinuity)
                {
                    failedStage = MicrophoneTestFailureCode.ProcessingUnavailable;
                    speechDetector.Reset();
                    processing.ResetActivation(true);
                    (processor as IVoiceNoiseSuppressionControl)?.ResetMicrophoneStream();
                    Array.Clear(originalDelay);
                    originalDelayPosition = 0;
                }

                var transferred = 0;
                try
                {
                    foreach (var block in blocks)
                    {
                        _stop.Token.ThrowIfCancellationRequested();
                        failedStage = MicrophoneTestFailureCode.ProcessingUnavailable;
                        var inputSignal = MicrophoneSignal.Measure(block.Samples.Span);
                        var samples = block.Samples.Span;
                        samples.CopyTo(rawSamples);
                        var activationSettings = Volatile.Read(ref _microphoneActivation);
                        var echoRunning = EchoDiagnostics.IsRunning;
                        reference.SetDiagnosticsReferenceEnabled(echoRunning);
                        if (echoRunning && !wasEchoRunning) speechDetector.Reset();
                        failedStage = MicrophoneTestFailureCode.SpeechDetectionUnavailable;
                        var voiceDetected = echoRunning && speechDetector.Process(samples);
                        failedStage = MicrophoneTestFailureCode.ProcessingUnavailable;
                        if (processor is IVoiceNoiseSuppressionControl settingsControl)
                        {
                            var requestedSettings = Volatile.Read(ref _webRtcSettings);
                            if (appliedTestSettings != requestedSettings || appliedEchoMode != echoRunning)
                            {
                                settingsControl.SetWebRtcSettings(echoRunning
                                    ? requestedSettings with
                                    {
                                        HighPassFilterEnabled = false,
                                        PreAmplifierEnabled = false
                                    }
                                    : requestedSettings);
                                appliedTestSettings = requestedSettings;
                                appliedEchoMode = echoRunning;
                            }
                        }

                        var effectiveActivation = echoRunning && activationSettings.SpeechActivationEnabled
                            ? activationSettings with { SpeechActivationEnabled = false }
                            : activationSettings;
                        var activationRms = processing.ProcessMicrophone(block, effectiveActivation);
                        var monitorDelay = activationSettings.SpeechActivationEnabled && !echoRunning
                            ? originalDelay.Length
                            : Math.Clamp(processing.MicrophoneLatencySamples +
                                         LookaheadPeakLimiter.GetLatencySamples(block.SampleRate), 0,
                                originalDelay.Length);
                        for (var i = 0; i < rawSamples.Length; i++)
                        {
                            var readPosition = (originalDelayPosition + originalDelay.Length - monitorDelay) %
                                               originalDelay.Length;
                            originalSamples[i] = monitorDelay == 0 ? rawSamples[i] : originalDelay[readPosition];
                            originalDelay[originalDelayPosition] = rawSamples[i];
                            originalDelayPosition = (originalDelayPosition + 1) % originalDelay.Length;
                        }

                        if (echoRunning)
                            EchoDiagnostics.ObserveMicrophone(rawSamples, processing.EchoSamples, voiceDetected,
                                normalizer.HadDiscontinuity,
                                processing.HasEchoSamples ||
                                !Volatile.Read(ref _webRtcSettings).EchoCancellationEnabled);
                        var gain = Volatile.Read(ref _microphoneGain);
                        var detectedForActivation = processing.ApplyActivation(block, gain, effectiveActivation,
                            activationRms);
                        if (voiceDetected || detectedForActivation)
                            Interlocked.Exchange(ref _speechSinceChartSample, 1);
                        var outputSignal = MicrophoneSignal.Measure(block.Samples.Span);
                        Volatile.Write(ref _inputLevel, MeterLevel(inputSignal.Rms));
                        Volatile.Write(ref _outputLevel, MeterLevel(outputSignal.Rms));
                        Volatile.Write(ref _inputRms, inputSignal.Rms);
                        Volatile.Write(ref _outputRms, outputSignal.Rms);
                        ObservePeak(inputSignal, ref _inputPeak, ref _inputPeakTime, ref _inputClipTime);
                        ObservePeak(outputSignal, ref _outputPeak, ref _outputPeakTime, ref _outputClipTime);
                        RefreshLevelTime();
                        var monitor = !echoRunning && Volatile.Read(ref _monitorEnabled) != 0;
                        if (!monitor) block.Samples.Span.Clear();
                        else if (Volatile.Read(ref _monitorOriginal) != 0) originalSamples.CopyTo(block.Samples.Span);
                        failedStage = MicrophoneTestFailureCode.PlaybackUnavailable;
                        if (echoRunning != wasEchoRunning)
                        {
                            while (delayed.TryDequeue(out var queued)) queued.Dispose();
                            await playback.StopTrackAsync(TrackId).ConfigureAwait(false);
                            await playback.StopTrackAsync(EchoTrackId).ConfigureAwait(false);
                        }

                        wasEchoRunning = echoRunning;
                        if (echoRunning)
                        {
                            var owner = MemoryPool<float>.Shared.Rent(480);
                            var probe = new AudioFrame(owner, 480, 48_000, 1, block.Timestamp);
                            EchoDiagnostics.FillProbe(probe.Samples.Span);
                            await playback.SubmitAsync(EchoTrackId, probe, _stop.Token).ConfigureAwait(false);
                        }

                        delayed.Enqueue(block);
                        transferred++;
                        if (delayed.Count > 15)
                            await playback.SubmitAsync(TrackId, delayed.Dequeue(), _stop.Token).ConfigureAwait(false);
                        Volatile.Write(ref _running, 1);
                        _ready.TrySetResult();
                        failedStage = MicrophoneTestFailureCode.CaptureUnavailable;
                    }
                }
                finally
                {
                    for (var i = transferred; i < blocks.Count; i++) blocks[i].Dispose();
                }
            }

            if (!_stop.IsCancellationRequested)
                throw new MicrophoneTestException(MicrophoneTestFailureCode.CaptureEnded);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _ready.TrySetCanceled();
        }
        catch (Exception error)
        {
            var failure = MicrophoneTestException.Classify(error, failedStage);
            Interlocked.CompareExchange(ref _failure, failure, null);
            _ready.TrySetException(failure);
        }
        finally
        {
            Cancel();
            EchoDiagnostics.Cancel();
            try
            {
                if (reference is not null) await reference.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref _failure,
                    MicrophoneTestException.Classify(error, MicrophoneTestFailureCode.PlaybackReferenceUnavailable),
                    null);
            }

            while (delayed.TryDequeue(out var pending)) pending.Dispose();
            try
            {
                await playback.StopTrackAsync(TrackId).ConfigureAwait(false);
                await playback.StopTrackAsync(EchoTrackId).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref _failure,
                    MicrophoneTestException.Classify(error, MicrophoneTestFailureCode.PlaybackUnavailable), null);
            }

            Volatile.Write(ref _running, 0);
        }
    }

    private void OnReferenceFailed(Exception error)
    {
        var failure = MicrophoneTestException.Classify(error, MicrophoneTestFailureCode.PlaybackReferenceUnavailable);
        Interlocked.CompareExchange(ref _failure, failure, null);
        _ready.TrySetException(failure);
        Cancel();
    }

    private void RefreshLevelTime()
    {
        Interlocked.Exchange(ref _levelTime, Stopwatch.GetTimestamp());
    }

    private static float MeterLevel(float rms)
    {
        return rms > 0.001f ? Math.Clamp((20 * MathF.Log10(rms) + 60) / 60, 0, 1) : 0;
    }

    private static bool Recent(long timestamp, double milliseconds)
    {
        return timestamp != 0 &&
               Stopwatch.GetElapsedTime(timestamp)
                   .TotalMilliseconds <= milliseconds;
    }

    private static void ObservePeak(MicrophoneSignal signal, ref float peak, ref long peakTime, ref long clipTime)
    {
        if (!Recent(Interlocked.Read(ref peakTime), 1_500) || signal.Peak >= Volatile.Read(ref peak))
        {
            Volatile.Write(ref peak, signal.Peak);
            Interlocked.Exchange(ref peakTime, Stopwatch.GetTimestamp());
        }

        if (signal.Clipped) Interlocked.Exchange(ref clipTime, Stopwatch.GetTimestamp());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Cancel();
        try
        {
            if (_worker is not null) await _worker.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await microphone.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    processor.Dispose();
                }
                finally
                {
                    try
                    {
                        await playback.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_stopSync)
                        {
                            _stopDisposed = true;
                            _stop.Dispose();
                        }
                    }
                }
            }
        }
    }
}
