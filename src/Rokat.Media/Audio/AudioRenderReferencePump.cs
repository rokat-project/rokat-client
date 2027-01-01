using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Owns one render reader while gating copies and normalization by prepared microphone/AEC demand.</summary>
internal sealed class AudioRenderReferencePump : IAsyncDisposable
{
    private readonly IAudioRenderReferenceSource _source;
    private readonly IVoiceProcessor _processor;
    private readonly Action<Exception> _failed;
    private readonly bool _failOnEnd;
    private readonly Action<AudioFrame>? _observeReference;
    private bool _diagnosticsRequired;
    private readonly CancellationTokenSource _stop;
    private readonly Lock _state = new();
    private bool _microphonePrepared;
    private bool _outputSwitchInProgress;
    private int _enabled;
    private int _generation;
    private volatile bool _hasFailed;
    private volatile bool _hasProcessedAudio;
    private int _disposed;

    public AudioRenderReferencePump(IAudioRenderReferenceSource source, IVoiceProcessor processor,
        Action<Exception> failed, bool failOnEnd = false,
        Action<AudioFrame>? observeReference = null, CancellationToken lifetime = default)
    {
        _source = source;
        _processor = processor;
        _failed = failed;
        _failOnEnd = failOnEnd;
        _observeReference = observeReference;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _source.SetReferenceEnabled(false);
        _processor.PlaybackReferenceRequirementChanged += RequirementChanged;
        Completion = Task.Run(RunAsync, CancellationToken.None);
    }

    private Task Completion { get; }

    public bool HasFailed => _hasFailed;
    public bool HasProcessedAudio => _hasProcessedAudio;

    public void SetDiagnosticsReferenceEnabled(bool enabled)
    {
        lock (_state)
        {
            if (_disposed != 0) return;
            _diagnosticsRequired = enabled;
            RefreshDemand();
        }
    }

    public void SetMicrophonePrepared(bool prepared)
    {
        lock (_state)
        {
            if (_disposed != 0) return;
            _microphonePrepared = prepared;
            RefreshDemand();
        }
    }

    public void SetOutputSwitchInProgress(bool inProgress)
    {
        lock (_state)
        {
            if (_disposed != 0) return;
            _outputSwitchInProgress = inProgress;
            RefreshDemand();
        }
    }

    private void RequirementChanged(object? sender, EventArgs args)
    {
        lock (_state)
        {
            if (_disposed == 0)
                RefreshDemand();
        }
    }

    private void RefreshDemand()
    {
        var enabled = !_outputSwitchInProgress && _microphonePrepared &&
                      (_processor.RequiresPlaybackReference || _diagnosticsRequired);
        if (Volatile.Read(ref _enabled) != 0 == enabled) return;
        // Close the consumer before changing/draining the producer; reopening starts a new normalization epoch.
        Volatile.Write(ref _enabled, 0);
        _source.SetReferenceEnabled(enabled);
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _enabled, enabled ? 1 : 0);
    }

    private async Task RunAsync()
    {
        var normalizer = new AudioBlockNormalizer();
        var normalizedGeneration = -1;
        var token = _stop.Token;
        try
        {
            await using var reader = _source.ReadRenderedAudioAsync(token).GetAsyncEnumerator(token);
            while (true)
            {
                var requestedGeneration = Volatile.Read(ref _generation);
                if (!await reader.MoveNextAsync().ConfigureAwait(false)) break;
                var input = reader.Current;
                var generation = Volatile.Read(ref _generation);
                if (normalizedGeneration != generation)
                {
                    normalizer.Reset();
                    normalizedGeneration = generation;
                }

                AudioFrame[] blocks;
                try
                {
                    if (requestedGeneration != generation || Volatile.Read(ref _enabled) == 0) continue;
                    blocks = normalizer.AppendArray(input);
                }
                finally
                {
                    input.Dispose();
                }

                try
                {
                    foreach (var block in blocks)
                    {
                        // The route switch waits for an in-flight reverse frame before closing the device.
                        lock (_state)
                        {
                            if (generation != _generation || _enabled == 0) break;
                            _processor.AddPlaybackReference(block);
                            if (!_hasProcessedAudio) _hasProcessedAudio = true;
                            _observeReference?.Invoke(block);
                        }
                    }
                }
                finally
                {
                    foreach (var block in blocks) block.Dispose();
                }
            }

            if (_failOnEnd && !token.IsCancellationRequested)
                throw new IOException("Playback reference ended during the microphone check.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _hasFailed = true;
            _failed(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Exception? disableFailure = null;
        lock (_state)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            Volatile.Write(ref _enabled, 0);
            Interlocked.Increment(ref _generation);
            _processor.PlaybackReferenceRequirementChanged -= RequirementChanged;
            try
            {
                _source.SetReferenceEnabled(false);
            }
            catch (Exception error)
            {
                disableFailure = error;
            }
            finally
            {
                _stop.Cancel();
            }
        }

        try
        {
            await Completion.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }

        if (disableFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disableFailure).Throw();
    }
}
