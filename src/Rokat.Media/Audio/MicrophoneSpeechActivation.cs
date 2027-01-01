namespace Rokat.Media.Audio;

public enum SpeechActivationState
{
    Disabled,
    Preparing,
    Active,
    Unavailable
}

/// <summary>Prepares streaming VAD away from capture and keeps speech activation closed until the requested detector is ready.</summary>
public sealed class MicrophoneSpeechActivation(Action<SpeechActivationState>? changed = null) : IDisposable
{
    private Task<MicrophoneSpeechDetector>? _preparation;
    private MicrophoneSpeechDetector? _detector;
    private bool _enabled;
    private bool _disposed;
    public SpeechActivationState State { get; private set; }
    public AudioProcessingFailure? Failure { get; private set; }

    /// <summary>Loads and warms the detector before capture begins, so model preparation cannot consume the first phrase.</summary>
    public async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Preparation remains owned until disposal even if a waiter cancels.
        _preparation ??= Task.Run(() => new MicrophoneSpeechDetector(), CancellationToken.None);
        SetState(SpeechActivationState.Preparing);
        try
        {
            _detector = await _preparation.WaitAsync(cancellationToken).ConfigureAwait(false);
            SetState(SpeechActivationState.Active);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            Failure = AudioProcessingFailure.FromException(error, AudioProcessingFailureStage.SpeechActivation);
            SetState(SpeechActivationState.Unavailable);
        }
    }

    /// <summary>Runs only on the microphone worker; neither preparation nor inference changes the input PCM.</summary>
    public bool Process(ReadOnlySpan<float> samples, bool enabled, float speechThreshold = 0.5f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!enabled)
        {
            if (_enabled) Reset();
            _enabled = false;
            SetState(SpeechActivationState.Disabled);
            return false;
        }

        if (!_enabled) Reset();

        _enabled = true;
        // Preparation remains owned until disposal even if a waiter cancels.
        _preparation ??= Task.Run(() => new MicrophoneSpeechDetector(), CancellationToken.None);
        if (!_preparation.IsCompleted)
        {
            SetState(SpeechActivationState.Preparing);
            return false;
        }

        if (Failure is not null)
        {
            SetState(SpeechActivationState.Unavailable);
            return false;
        }

        if (!_preparation.IsCompletedSuccessfully)
        {
            var error = _preparation.Exception?.GetBaseException() ??
                        new InvalidOperationException("VAD preparation failed.");
            Failure = AudioProcessingFailure.FromException(error, AudioProcessingFailureStage.SpeechActivation);
            SetState(SpeechActivationState.Unavailable);
            return false;
        }

        _detector ??= _preparation.Result;
        try
        {
            var detected = _detector.Process(samples, speechThreshold);
            SetState(SpeechActivationState.Active);
            return detected;
        }
        catch (Exception error)
        {
            Failure = AudioProcessingFailure.FromException(error, AudioProcessingFailureStage.SpeechActivation);
            SetState(SpeechActivationState.Unavailable);
            return false;
        }
    }

    public void Reset()
    {
        _detector?.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleasePreparation();
        SetState(SpeechActivationState.Disabled);
    }

    private void ReleasePreparation()
    {
        if (_preparation is { } task)
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully) completed.Result.Dispose();
                else _ = completed.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _preparation = null;
        _detector = null;
    }

    private void SetState(SpeechActivationState state)
    {
        if (State == state) return;
        State = state;
        changed?.Invoke(state);
    }
}
