namespace Rokat.Client.Core.Media;

/// <summary>Holds microphone suppression leases for voice message recording across room transitions.</summary>
public sealed partial class GlobalMediaCoordinator
{
    private readonly Lock _voiceMessageMuteSync = new();
    private int _voiceMessageMuteOwners;

    /// <summary>Keeps transmission closed across room changes without altering user mute, PTT or server permissions.</summary>
    public async Task<IDisposable> SuppressMicrophoneForVoiceMessageAsync(CancellationToken cancellationToken = default)
    {
        var lease = AcquireVoiceMessageSuppression();
        try
        {
            await _voice.AcknowledgeVoiceMessageSuppressionAsync(cancellationToken).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private VoiceMessageMicrophoneLease AcquireVoiceMessageSuppression()
    {
        lock (_voiceMessageMuteSync)
        {
            ThrowIfDisposed();
            if (_voiceMessageMuteOwners == 0) _voice.SetVoiceMessageMuted(true);
            _voiceMessageMuteOwners++;
            return new VoiceMessageMicrophoneLease(this);
        }
    }

    private void ReleaseVoiceMessageSuppression()
    {
        lock (_voiceMessageMuteSync)
        {
            if (--_voiceMessageMuteOwners == 0) _voice.SetVoiceMessageMuted(false);
        }
    }

    /// <summary>Releases only this recording's share of the microphone gate.</summary>
    private sealed class VoiceMessageMicrophoneLease(GlobalMediaCoordinator coordinator)
        : IDisposable
    {
        private GlobalMediaCoordinator? _coordinator = coordinator;

        public void Dispose()
        {
            Interlocked.Exchange(ref _coordinator, null)?.ReleaseVoiceMessageSuppression();
        }
    }
}
