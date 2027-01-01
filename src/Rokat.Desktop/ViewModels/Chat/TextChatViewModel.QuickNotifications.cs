using Avalonia.Threading;
using Rokat.Client.Core.Text;
using Rokat.Contracts;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Bridges transient quick notifications between one server session and the desktop shell.</summary>
public sealed partial class TextChatViewModel
{
    public Task SendQuickNotificationAsync(QuickNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _coordinator.SendQuickNotificationAsync(request, cancellationToken);
    }

    private void OnQuickNotificationReceived(TextChannelCoordinator coordinator, QuickNotificationReceived notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || coordinator.State != TextConnectionState.Connected ||
                !ReferenceEquals(coordinator, _coordinator)) return;
            QuickNotificationReceived?.Invoke(this, notice);
        });
    }
}
