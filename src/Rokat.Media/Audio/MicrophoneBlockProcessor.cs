using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Shares production microphone DSP and speech gating, exposing the intermediate samples for local diagnostics.</summary>
internal sealed class MicrophoneBlockProcessor(
    IVoiceProcessor processor,
    Action<SpeechActivationState>? speechActivationChanged = null) : IDisposable
{
    private readonly MicrophoneSpeechActivation _speechActivation = new(speechActivationChanged);
    private readonly PushToTalkClickSuppressor _clickSuppressor = new();
    private int _pressBlocksRemaining;
    private readonly float[] _echoSamples = new float[AudioBlockNormalizer.SamplesPerBlock];
    private MicrophoneActivationGate _activation = new();

    public AudioProcessingFailure? SpeechActivationFailure => _speechActivation.Failure;
    public ReadOnlySpan<float> EchoSamples => _echoSamples;
    public bool HasEchoSamples { get; private set; }
    public int MicrophoneLatencySamples => (processor as IVoiceProcessingLatencyControl)?.MicrophoneLatencySamples ?? 0;

    public Task PrepareAsync(CancellationToken cancellationToken)
    {
        return _speechActivation.PrepareAsync(cancellationToken);
    }

    /// <summary>Runs DSP and retains the pre-gain echo-cancelled signal; diagnostics can observe the block before gating.</summary>
    public float ProcessMicrophone(AudioFrame block, MicrophoneActivationSettings settings, bool newPushToTalkPress = false)
    {
        if (newPushToTalkPress)
        {
            _clickSuppressor.Reset();
            // Six normalized 10 ms blocks, independent of callback size and timestamp rounding.
            _pressBlocksRemaining = 6;
        }

        if (_pressBlocksRemaining > 0)
        {
            _pressBlocksRemaining--;
            _clickSuppressor.Process(block.Samples.Span, lastBlock: _pressBlocksRemaining == 0);
            if (_pressBlocksRemaining == 0) _clickSuppressor.Reset();
        }

        (processor as IVoiceProcessingLatencyControl)?.SetFixedMicrophoneLatency(settings.SpeechActivationEnabled);
        block.Samples.Span.CopyTo(_echoSamples);
        var activationRms = processor.ProcessMicrophone(block);
        HasEchoSamples = processor is IVoiceEchoDiagnostics echo && echo.TryCopyEchoCancelledSamples(_echoSamples);
        return activationRms;
    }

    /// <summary>Finishes the processed block after callers record diagnostics and read the current privacy gate.</summary>
    public bool ApplyActivation(AudioFrame block, float gain, MicrophoneActivationSettings settings,
        float activationRms,
        bool gated = false)
    {
        var speechDetected = _speechActivation.Process(_echoSamples, settings.SpeechActivationEnabled && !gated,
            settings.SpeechThreshold);
        if (_speechActivation.State == SpeechActivationState.Unavailable || gated) _activation.Reset();
        if (!gated)
            _activation.Process(block, gain, settings, activationRms, speechDetected, MicrophoneLatencySamples);
        return speechDetected;
    }

    public void SuppressActivation()
    {
        _activation.Reset();
        _speechActivation.Process([], false);
        ClearInputHistory();
    }

    public void ResetActivation(bool restartGate = false)
    {
        _activation.Reset();
        if (restartGate) _activation = new MicrophoneActivationGate();
        _speechActivation.Reset();
        ClearInputHistory();
    }

    private void ClearInputHistory()
    {
        _pressBlocksRemaining = 0;
        _clickSuppressor.Reset();
        Array.Clear(_echoSamples);
        HasEchoSamples = false;
    }

    public void Dispose()
    {
        _activation.Reset();
        ClearInputHistory();
        _speechActivation.Dispose();
    }
}
