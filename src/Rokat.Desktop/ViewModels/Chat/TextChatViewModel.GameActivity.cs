using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Forwards ephemeral game changes and refreshes visible member rows without persisting game history.</summary>
public sealed partial class TextChatViewModel
{
    public event Action<TextChatViewModel, GameActivityChanged>? GameActivityChanged;

    internal Task SetGameActivityAsync(GameActivityDto? activity, CancellationToken cancellationToken)
    {
        return _coordinator.SetGameActivityAsync(activity, cancellationToken);
    }

    private void OnGameActivityPublishFailed(Client.Core.Text.TextChannelCoordinator coordinator,
        Exception exception)
    {
        _logger.WriteSafeFailure(exception, "GameActivityPublish");
    }

    private void OnGameActivityChanged(Client.Core.Text.TextChannelCoordinator coordinator,
        GameActivityChanged notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            OnMemberPresenceChanged(_coordinator, new MemberPresenceChanged(1));
            GameActivityChanged?.Invoke(this, notice);
        });
    }
}
