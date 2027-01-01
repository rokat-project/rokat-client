namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Suspends microphone monitoring and room transmission while recording a voice message.</summary>
public sealed partial class VoiceViewModel
{
    private readonly HashSet<VoiceMessageRecordingLease> _pendingRecordings = [];

    public string VoiceMessageInputId => SelectedMicrophone?.Id ?? _audioPreferences.InputId;

    /// <summary>Stops microphone monitoring and acquires a transmission gate for local message recording.</summary>
    public async Task<IAsyncDisposable> BeginVoiceMessageRecordingAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _microphoneTestStopVersion);
        _microphoneTest?.Cancel();
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var lease = new VoiceMessageRecordingLease(this);
            if (_media is { } media)
                lease.Suppression = await media.SuppressMicrophoneForVoiceMessageAsync(cancellationToken).ConfigureAwait(false);
            else
                _pendingRecordings.Add(lease);
            return lease;
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>Defers suppression until media is created if recording starts outside a room.</summary>
    private sealed class VoiceMessageRecordingLease(VoiceViewModel owner) : IAsyncDisposable
    {
        public volatile IDisposable? Suppression;

        public async ValueTask DisposeAsync()
        {
            // An attached gate is already idempotent and can be released during a slow room transition.
            if (Suppression is { } suppression)
            {
                suppression.Dispose();
                return;
            }

            await owner._operations.WaitAsync().ConfigureAwait(false);
            try
            {
                owner._pendingRecordings.Remove(this);
                Suppression?.Dispose();
                Suppression = null;
            }
            finally
            {
                owner._operations.Release();
            }
        }
    }
}
