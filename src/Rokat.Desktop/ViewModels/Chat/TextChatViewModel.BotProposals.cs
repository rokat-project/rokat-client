using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reconciles permission requests on connection, access changes and server invalidations.</summary>
public sealed partial class TextChatViewModel
{
    private readonly BotProposalInbox _botProposals = new();
    private readonly BotProposalRefresh _proposalRefresh = new();

    internal event Action<TextChatViewModel, IReadOnlyList<BotInstallationDto>>? BotProposalSnapshotChanged;
    internal event Action<TextChatViewModel, BotInstallationDto, CancellationToken>? BotProposalReceived;
    internal int PendingBotProposalCount => _botProposals.Count;
    internal bool CanReviewBotProposals => !_lifetimeToken.IsCancellationRequested &&
        _coordinator.State == TextConnectionState.Connected && HasBotProposalAccess(AdministrationPermissions) &&
        HasBotProposalAccess(_coordinator.ServerPermissions);

    private static bool HasBotProposalAccess(ChannelPermission permissions) =>
        permissions.HasFlag(ChannelPermission.OpenAdminPanel | ChannelPermission.ManageIntegrations);

    internal void StartBotProposalMonitoring()
    {
        if (_botRealtime is null) return;
        _botRealtime.BotProposalsChanged += OnBotProposalsChanged;
        if (CanReviewBotProposals) RefreshBotProposals();
    }

    private void StopBotProposalMonitoring()
    {
        if (_botRealtime is not null) _botRealtime.BotProposalsChanged -= OnBotProposalsChanged;
        _proposalRefresh.Cancel();
        _botProposals.Dispose();
    }

    private void OnBotProposalsChanged() => Dispatcher.UIThread.Post(RefreshBotProposals);

    internal void RefreshBotProposals()
    {
        if (BotProposalSnapshotChanged is null || _lifetimeToken.IsCancellationRequested) return;
        if (!HasBotProposalAccess(AdministrationPermissions))
        {
            _proposalRefresh.Cancel();
            ApplyBotProposals([]);
            return;
        }
        if (CanReviewBotProposals && _proposalRefresh.Queue())
            StartBackgroundOperation(() => _proposalRefresh.RunAsync(_lifetimeToken, () => CanReviewBotProposals,
                ct => _apis.Bots.GetBotIntegrationsAsync(ServerAddress, _featureAccessToken, ct),
                ApplyBotProposals, error => _logger.WriteSafeFailure(error, "BotProposalRefresh")));
    }

    private void ApplyBotProposals(IReadOnlyList<BotInstallationDto> installations)
    {
        _botProposals.Apply(installations, (bot, token) =>
        {
            if (!_doNotDisturb) BotProposalReceived?.Invoke(this, bot, token);
        });
        BotProposalSnapshotChanged?.Invoke(this, installations);
    }
}
