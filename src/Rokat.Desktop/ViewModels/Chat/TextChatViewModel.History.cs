using System.Collections.Specialized;
using Avalonia.Threading;
using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Presents history progress and loads history for the active chat channel.</summary>
public sealed partial class TextChatViewModel
{
    private Task? _historyWarmup;
    private CancellationTokenSource _historySelectionLifetime = new();
    private BootstrapResponse? _appliedSnapshot;
    private ProfileDto? _appliedProfileSnapshot;
    public bool IsHistoryLoading => SelectedSummary is { } channel && _coordinator.IsHistoryLoading(channel.Id);

    public bool IsInitialHistoryLoading => SelectedChat is { CanRead: true } channel &&
                                           _coordinator.IsChannelReadable(channel.Id) &&
                                           !_coordinator.HasInitialHistory(channel.Id);

    public bool HasMoreHistory => SelectedSummary is { } channel && _coordinator.HasMoreHistory(channel.Id);
    public bool HasNewerHistory => SelectedSummary is { } channel && _coordinator.HasNewerHistory(channel.Id);
    public IReadOnlyCollection<ChannelSummary> ServerChannels => _coordinator.Channels;

    /// <summary>Captures the current visible row immediately before a timeline mutation, after any network wait.</summary>
    public event EventHandler? MessagesUpdating;

    /// <summary>Ends one synchronous timeline update so the view positions the resulting collection once.</summary>
    public event EventHandler? MessagesUpdated;

    private void SetLocatedMessage(Guid messageId)
    {
        foreach (var row in Messages) row.IsLocated = row.Message.MessageId == messageId;
    }

    private void NotifyMessageNavigation(Guid messageId)
    {
        NavigationMessenger.Send(new NavigateToMessageRequest(messageId), NavigationToken);
    }

    private void StartHistoryWarmup()
    {
        if (_clearingDataCache || ClientCache.Shared.IsClearing) return;
        if (_historyWarmup is { IsCompleted: false }) return;
        var cacheToken = _historyCacheLifetime.Token;
        StartBackgroundOperation(() => _historyWarmup = RunHistoryOperationAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cacheToken);
            try
            {
                await _coordinator.WarmHistoryAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
        }));
    }

    private void EnsureSelectedHistory()
    {
        if (!_viewActive || _clearingDataCache || ClientCache.Shared.IsClearing) return;
        if (SelectedChat is not { CanRead: true } channel) return;
        var cacheToken = _historyCacheLifetime.Token;
        var selectionToken = _historySelectionLifetime.Token;
        StartBackgroundOperation(() => RunHistoryOperationAsync(async () =>
        {
            using var linked =
                CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cacheToken, selectionToken);
            try
            {
                await _coordinator.EnsureHistoryAsync(channel.Id, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
        }));
    }

    public Task LoadOlderHistoryAsync()
    {
        if (SelectedChat is not { CanRead: true } channel || IsHistoryLoading ||
            !HasMoreHistory) return Task.CompletedTask;
        return StartHistoryWindowOperationAsync(channel.Id,
            token => _coordinator.LoadOlderHistoryAsync(channel.Id, token), CancellationToken.None);
    }

    public Task LoadNewerHistoryAsync()
    {
        if (SelectedChat is not { CanRead: true } channel || IsHistoryLoading ||
            !HasNewerHistory)
            return Task.CompletedTask;
        return StartHistoryWindowOperationAsync(channel.Id,
            token => _coordinator.LoadNewerHistoryAsync(channel.Id, token), CancellationToken.None);
    }

    internal Task RestoreHistoryPositionAsync(Guid channelId, long? anchorSequence,
        CancellationToken cancellationToken = default)
    {
        return StartHistoryWindowOperationAsync(channelId, token => anchorSequence is > 0
            ? _coordinator.RestoreHistoryPositionAsync(channelId, anchorSequence.Value, token)
            : _coordinator.FollowLatestHistoryAsync(channelId, token), cancellationToken);
    }

    internal long? GetFirstUnreadSequence(Guid channelId) =>
        SelectedChat?.Id == channelId ? _coordinator.GetFirstUnreadSequence(channelId) : null;

    internal Task RestoreUnreadHistoryPositionAsync(Guid channelId, long sequence, CancellationToken cancellationToken) =>
        StartHistoryWindowOperationAsync(channelId,
            token => _coordinator.RestoreUnreadHistoryPositionAsync(channelId, sequence, token), cancellationToken);

    internal Task FollowLatestHistoryAsync(CancellationToken cancellationToken = default)
    {
        return SelectedChat is { CanRead: true } channel
            ? StartHistoryWindowOperationAsync(channel.Id,
                token => _coordinator.FollowLatestHistoryAsync(channel.Id, token), cancellationToken)
            : Task.CompletedTask;
    }

    internal void ReportHistoryViewport(long firstSequence, long lastSequence, long? anchorSequence, bool followLatest)
    {
        if (SelectedChat is not { CanRead: true } channel || _clearingDataCache) return;
        _coordinator.SetHistoryViewport(channel.Id, firstSequence, lastSequence, anchorSequence, followLatest);
    }

    private Task StartHistoryWindowOperationAsync(Guid channelId, Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        if (_clearingDataCache || ClientCache.Shared.IsClearing || _lifetimeToken.IsCancellationRequested ||
            SelectedChat is not { CanRead: true } selected || selected.Id != channelId) return Task.CompletedTask;
        var cacheToken = _historyCacheLifetime.Token;
        var selectionToken = _historySelectionLifetime.Token;
        var task = Task.CompletedTask;
        StartBackgroundOperation(() => task = RunHistoryOperationAsync(async () =>
        {
            using var linked =
                CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cacheToken, selectionToken,
                    cancellationToken);
            try
            {
                await operation(linked.Token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!linked.IsCancellationRequested && SelectedSummary?.Id == channelId) ApplyPendingChannelRefresh();
                }, DispatcherPriority.Default, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
            catch (Exception) when (linked.IsCancellationRequested)
            {
                // A completed response from the previous selection cannot fail the current screen.
            }
        }));
        return task;
    }

    private HistoryRowRetention HistoryRetention => field ??= new HistoryRowRetention(
        Messages, () => SelectedSummary?.Id, () => ReplyTarget, () => !_lifetimeToken.IsCancellationRequested,
        (channel, messages) => _coordinator.SetHistoryProtectedMessages(channel, messages));

    private void OnHistoryRowsChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        HistoryRetention.OnRowsChanged(args);

    private void RefreshHistoryProtection() => HistoryRetention.RefreshProtection();
    private void RetainProtectedHistoryRow(Models.Chat.ChatMessageItem row) => HistoryRetention.RetainProtectedRow(row);
    private void ClearRetainedHistoryRows() => HistoryRetention.ClearRetainedRows();

    private void RefreshRetainedHistoryRows(Guid channelId)
    {
        foreach (var row in HistoryRetention.Retained.Values.ToArray())
        {
            row.UpdatePermissions(Permissions);
            row.SetProfileSession(ProfileSession);
            if (_coordinator.GetMessageSnapshot(channelId, row.Message.MessageId) is { } snapshot &&
                row.NeedsUpdate(snapshot))
                row.Update(snapshot);
            if (ReferenceEquals(ReplyTarget, row) && !row.CanRetainDraftReply) ReplyTarget = null;
        }

        HistoryRetention.ReleaseUnprotectedRows();
    }

    private async Task RunHistoryOperationAsync(Func<Task> operation)
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            OnOperationFailed(_coordinator, exception);
        }
    }

    private void ApplySharedSnapshot()
    {
        if (_coordinator.Snapshot is not { } snapshot) return;
        if (ReferenceEquals(_appliedSnapshot, snapshot)) return;
        var metadataChanged = _appliedSnapshot is { } previous && !previous.Channels.SequenceEqual(snapshot.Channels);
        _appliedSnapshot = snapshot;
        if (snapshot.Profile is { } profile && !ReferenceEquals(_appliedProfileSnapshot, profile))
        {
            _appliedProfileSnapshot = profile;
            ProfileSession?.ApplyProfile(profile);
        }

        if (snapshot.ServerInfo is { } info) ServerInfoChanged?.Invoke(this, info);
        OnPropertyChanged(nameof(CanUseBotCommands));
        OnPropertyChanged(nameof(HasComposerActions));
        OnPropertyChanged(nameof(ServerChannels));
        if (!metadataChanged) return;

        _directoryRefresh.RequestRefresh();
        _voicePresenceRefresh.RequestRefresh();
    }
}
