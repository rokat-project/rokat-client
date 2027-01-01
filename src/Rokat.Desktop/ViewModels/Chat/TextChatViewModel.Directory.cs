using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Services.Cache;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns cancellable member snapshots without coupling directory failures to server activity.</summary>
public sealed partial class TextChatViewModel
{
    private readonly SnapshotRefreshWorker<MemberDirectoryResponse> _directoryRefresh;
    public MemberDirectory MemberDirectory { get; } = new();

    /// <summary>Retires the previous snapshot and cancels requests when its authorization is no longer usable.</summary>
    private void InvalidateMemberDirectory()
    {
        ProfileSession?.ClearScope("members");
        PauseMemberDirectory();
        MemberDirectory.Clear();
    }

    private void PauseMemberDirectory()
    {
        _directoryRefresh.Pause();
    }

    private void StartMemberDirectory()
    {
        if (_clearingDataCache || ClientCache.Shared.IsClearing) return;
        if (!IsAvailable || _lifetimeToken.IsCancellationRequested
                         || _coordinator.State != TextConnectionState.Connected) return;
        _directoryRefresh.Start(_featureAccessToken, _lifetimeToken);
    }

    private void OnMemberPresenceChanged(TextChannelCoordinator coordinator, MemberPresenceChanged notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || coordinator.State != TextConnectionState.Connected) return;
            _directoryRefresh.RequestRefresh();
            StartMemberDirectory();
        });
    }

    private SnapshotRefreshWorker<MemberDirectoryResponse> CreateMemberDirectoryRefresh()
    {
        return new SnapshotRefreshWorker<MemberDirectoryResponse>(
            (token, ct) => _directoryApi.GetMembersAsync(SessionContext.ServerAddress, token, ct),
            token => !_clearingDataCache && !ClientCache.Shared.IsClearing && token == _featureAccessToken &&
                     _coordinator.State == TextConnectionState.Connected,
            snapshot => MemberDirectory.Apply(snapshot, ProfileSession),
            exception =>
            {
                _logger.WriteSafeFailure(exception, "MemberDirectorySnapshot", LogEventLevel.Debug);
                if (IsAccessDenied(exception)) InvalidateMemberDirectory();
            });
    }

    private Task StopMemberDirectoryAsync()
    {
        return _directoryRefresh.StopAsync();
    }
}
