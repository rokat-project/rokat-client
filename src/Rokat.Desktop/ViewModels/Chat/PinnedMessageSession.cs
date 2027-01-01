using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Serializes pin reads, coalesces invalidations and discards late results after a channel change.</summary>
internal sealed class PinnedMessageSession(ITextChannelApi api, ChatReadContext context, Func<Guid, bool> canRead)
{
    private CancellationTokenSource? _request;
    public bool IsLoading => _request is not null;
    public bool IsDirty { get; private set; }
    public PinnedMessageSnapshot Snapshot { get; } = new();
    public event Action? Updated;

    public void Reset()
    {
        IsDirty = false;
        _request?.Cancel();
        Snapshot.Clear();
    }

    public bool Queue(Guid channelId, MessageDto? changed, bool panelOpen)
    {
        if (context.Lifetime.IsCancellationRequested || !canRead(channelId)) return false;
        if (changed is not null && (!panelOpen || !IsLoading && !Snapshot.Messages.Any(pin =>
                pin.Message.MessageId == changed.MessageId && pin.Message.Version < changed.Version))) return false;
        IsDirty = true;
        return !IsLoading;
    }

    public async Task RefreshAsync(Guid channelId, CancellationToken selection)
    {
        if (IsLoading || selection.IsCancellationRequested || context.Lifetime.IsCancellationRequested ||
            !canRead(channelId)) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime, selection);
        _request = request;
        try
        {
            do
            {
                IsDirty = false;
                var pins = await api.GetPinsAsync(context.Address, context.AccessToken, channelId, request.Token);
                if (request.IsCancellationRequested || !canRead(channelId)) return;
                Snapshot.Replace(pins.Messages);
                Updated?.Invoke();
            } while (IsDirty && !request.IsCancellationRequested && canRead(channelId));
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (request.IsCancellationRequested || !canRead(channelId)) { }
        finally
        {
            _request = null;
            // A feature refresh can replace the token without changing the selected channel.
            if (request.IsCancellationRequested && !context.Lifetime.IsCancellationRequested && canRead(channelId))
                IsDirty = true;
        }
    }
}
