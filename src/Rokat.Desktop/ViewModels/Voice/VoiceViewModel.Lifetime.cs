namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Closes microphone gates and releases voice session resources.</summary>
public sealed partial class VoiceViewModel
{
    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    public bool CleanupCompleted => _disposeTask?.IsCompleted == true;

    /// <summary>Immediately closes the microphone gate even if the operating system is ending the UI loop.</summary>
    public void BeginShutdown()
    {
        _microphoneTest?.Cancel();
        StopMicrophoneTestTimer();
        if (_echoCheck is { } echo) CloseEchoCheck(echo);
        _media?.SetMuted(true);
        _media?.SetPushToTalkPressed(false);
        _lifetime.Cancel();
        lock (_joinSync)
        {
            _joinCancellation?.Cancel();
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        BeginShutdown();
        Video?.Dispose();
        _hotkey.StateChanged -= OnHotkeyChanged;
        _media?.SetPushToTalkPressed(false);
        try
        {
            await _hotkey.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.Warning("Hotkey cleanup failed: {ErrorType}", exception.GetType().Name);
        }

        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
            if (_media is not null)
            {
                _media.SoundRequested -= OnVoiceSoundRequested;
                _media.Changed -= OnMediaChanged;
                _media.SpeakingChanged -= OnSpeakingChanged;
                await _media.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _operations.Release();
        }
    }
}
