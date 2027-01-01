namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks the channel and cancellation lifetime of the active voice publication.</summary>
internal sealed class VoicePublicationSession
{
    private CancellationTokenSource? _request;
    public Guid? Channel { get; private set; }

    public CancellationTokenSource Begin(Guid channel, CancellationToken lifetime)
    {
        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _request = request;
        Channel = channel;
        return request;
    }

    public bool IsCurrent(CancellationTokenSource request) => ReferenceEquals(_request, request);

    public void End(CancellationTokenSource request)
    {
        if (!IsCurrent(request)) return;
        _request = null;
        Channel = null;
    }

    public void Cancel() => _request?.Cancel();
    public Task CancelAsync() => _request?.CancelAsync() ?? Task.CompletedTask;
}
