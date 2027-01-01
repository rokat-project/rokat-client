using Rokat.Desktop.Services.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Owns the cancellable local output preview while it is playing.</summary>
internal sealed class OutputPreviewSession
{
    private CancellationTokenSource? _request;

    public void Cancel() => _request?.Cancel();

    public async Task PlayAsync(string? deviceId, float volume, CancellationToken lifetime)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _request = request;
        try
        {
            await DesktopAudioPreview.PlayOutputAsync(deviceId, volume, request.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
        }
    }
}
