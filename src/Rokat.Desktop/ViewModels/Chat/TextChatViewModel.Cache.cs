namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Discards replaceable server snapshots without touching drafts, outgoing operations or read cursors.</summary>
public sealed partial class TextChatViewModel
{
    private readonly IDisposable _cacheRegistration;
    private bool _clearingDataCache;
    private CancellationTokenSource _historyCacheLifetime = new();

    internal event Action? DataCacheResetting;

    public void ClearDataCache()
    {
        if (_lifetimeToken.IsCancellationRequested) return;
        _clearingDataCache = true;
        CancelMessageDelete();
        var previous = _historyCacheLifetime;
        _historyCacheLifetime = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        _coordinator.ClearHistoryCache();
        ClearPinnedMessages();
        DataCacheResetting?.Invoke();
        _messageSnapshot = null;
        _messageAvatarSnapshot = null;
        // Keep the editor itself so a pending save still owns the row when history returns.
        foreach (var item in HistoryRetention.ActiveRows.Where(item => item.IsEditing))
            RetainProtectedHistoryRow(item);
        Messages.Clear();
        PauseMemberDirectory();
        MemberDirectory.Clear();
        Participants.Clear();
        foreach (var channel in _coordinator.Channels) _participantStore.Clear(channel.Id);
        _featureLoads.Cancel();
        _featureScope = null;
        Catalog?.ClearDataCache();
    }

    internal void ResumeDataLoading()
    {
        if (_lifetimeToken.IsCancellationRequested) return;
        _clearingDataCache = false;
        EnsureSelectedHistory();
        StartMemberDirectory();
        StartChannelFeatureLoad();
        if (SelectedSummary is { } channel) OnPinsChanged(_coordinator, channel.Id);
    }
}
