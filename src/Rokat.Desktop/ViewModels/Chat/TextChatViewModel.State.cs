using Avalonia.Threading;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Projects coordinator events into the current chat state.</summary>
public sealed partial class TextChatViewModel
{
    private void OnCoordinatorStateChanged(TextChannelCoordinator coordinator)
    {
        var state = coordinator.State;
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            if (state is TextConnectionState.Failed or TextConnectionState.Disconnected)
            {
                RefreshCatalogPermissions();
                InvalidateMemberDirectory();
                InvalidateVoicePresence();
            }
            else if (state != TextConnectionState.Connected)
            {
                PauseMemberDirectory();
                PauseVoicePresence();
            }

            RefreshConnectionStateText();
            if (state == TextConnectionState.Connected) ClearTransportError();
            OnPropertyChanged(nameof(IsAvailable));
            OnPropertyChanged(nameof(CanReconnect));
            ReconnectCommand.NotifyCanExecuteChanged();
            if (state == TextConnectionState.Connected && CanReviewBotProposals) RefreshBotProposals();
            if (coordinator.State != TextConnectionState.Connected) return;

            OnPropertyChanged(nameof(ServerAppearance));
            ApplySharedSnapshot();
            RefreshChannels();
            StartHistoryWarmup();
            StartMemberDirectory();
            StartVoicePresence();
            foreach (var attempt in BotAttempts.Values.ToArray()) _ = RefreshBotAttemptAsync(attempt);
        });
    }

    private void OnCoordinatorSnapshotChanged(TextChannelCoordinator coordinator)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !IsAvailable) return;
            ApplySharedSnapshot();
            RefreshChannels();
            if (coordinator.State == TextConnectionState.Connected) StartHistoryWarmup();
        });
    }

    private void OnCoordinatorProfileChanged(TextChannelCoordinator coordinator, ProfileChanged notice)
    {
        ProfileChanged?.Invoke(this, notice);
    }

    private void OnCoordinatorChannelChanged(TextChannelCoordinator coordinator, Guid channelId)
    {
        if (Interlocked.Exchange(ref _channelRefreshScheduled, 1) != 0) return;
        Dispatcher.UIThread.Post(ApplyPendingChannelRefresh, DispatcherPriority.Background);
    }

    private void ApplyPendingChannelRefresh()
    {
        if (Interlocked.Exchange(ref _channelRefreshScheduled, 0) == 0 || _lifetimeToken.IsCancellationRequested) return;
        RefreshChannels();
        if (_viewActive) RefreshTyping();
    }
}
