using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Refreshes authoritative channel metadata before opening a newly created room's existing chat.</summary>
public sealed partial class TextChatViewModel
{
    public async Task RefreshTemporaryRoomAsync(Guid channelId)
    {
        try
        {
            await _coordinator.RefreshAsync(_lifetimeToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_lifetimeToken.IsCancellationRequested) SelectChannel(channelId);
            });
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_lifetimeToken.IsCancellationRequested) return;
                _logger.WriteSafeFailure(exception, "TextChannelAction");
                SetActionError(exception);
            });
        }
    }
}
