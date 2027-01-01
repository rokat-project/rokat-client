namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Cancels chat work and releases its owned resources.</summary>
public sealed partial class TextChatViewModel
{
    /// <summary>Immediately cancels this chat's directory and background work while desktop exit drains other owners.</summary>
    internal void BeginShutdown()
    {
        _lifetime.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        UnsavedChanges.CancelFor(this);
        ResetBotCommandScope();
        StopBotProposalMonitoring();
        if (_botRealtime is not null) _botRealtime.BotInteractionChanged -= OnBotInteractionChangedAsync;
        ClearBotInteractionPresentation();
        CancelSearch();
        ServerEmojis.Dispose();
        _historySelectionLifetime.Cancel();
        Messages.CollectionChanged -= OnHistoryRowsChanged;
        HistoryRetention.Dispose();
        _cacheRegistration.Dispose();
        _historyCacheLifetime.Cancel();
        _historyCacheLifetime.Dispose();
        await _lifetime.CancelAsync();
        _forumSubmissions.Clear();
        _forumDrafts.Clear();
        _coordinator.PinsChanged -= OnPinsChanged;
        _coordinator.MessageContentChanged -= OnMessageContentChanged;
        await DisposeVoiceMessagesAsync().ConfigureAwait(false);
        InvalidateVoicePresence();
        await StopMemberDirectoryAsync().ConfigureAwait(false);
        await StopVoicePresenceAsync().ConfigureAwait(false);
        CancelPendingTyping();
        await _readCursor.DisposeAsync().ConfigureAwait(false);
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _coordinator.SessionRevoked -= OnProfileSessionRevoked;
        _coordinator.SnapshotChanged -= OnCoordinatorSnapshotChanged;
        _coordinator.VoicePresenceChanged -= OnVoicePresenceChanged;
        _coordinator.QuickNotificationReceived -= OnQuickNotificationReceived;
        _coordinator.MemberModerationNoticeReceived -= OnMemberModerationNoticeReceived;
        _coordinator.ProfileChanged -= OnCoordinatorProfileChanged;
        _coordinator.GameActivityChanged -= OnGameActivityChanged;
        _coordinator.GameActivityPublishFailed -= OnGameActivityPublishFailed;
        _coordinator.MemberPresenceChanged -= OnMemberPresenceChanged;
        _coordinator.ChannelParticipantChanged -= OnChannelParticipantChanged;
        _coordinator.ChannelChanged -= OnCoordinatorChannelChanged;
        _coordinator.OutgoingChanged -= OnOutgoingChanged;
        _coordinator.DeliveryNotificationRequested -= OnDeliveryNotificationRequested;
        _coordinator.OperationFailed -= OnOperationFailed;
        _coordinator.PresenceFailed -= OnPresenceFailed;
        _coordinator.PresenceRecovered -= OnPresenceRecovered;
        _coordinator.ScopeRevoked -= OnScopeRevoked;
        _coordinator.ReadPositionReset -= _readCursor.ResetHistory;
        _coordinator.NotificationBannersDisabled -= OnNotificationBannersDisabled;
        _coordinator.ProfileChannelMuteChanged -= OnProfileChannelMuteChanged;
        _coordinator.DeviceNotificationRoutingChanged -= OnDeviceNotificationRoutingChanged;
        if (_notificationService is not null)
            await _notificationService.CancelAsync(ContextKey, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        await _backgroundOperations.DrainAsync().ConfigureAwait(false);
        await _featureLoads.StopAsync().ConfigureAwait(false);
        if (Catalog is { } catalog)
        {
            catalog.PropertyChanged -= OnCatalogChanged;
            await catalog.DisposeAsync().ConfigureAwait(false);
        }

        await Task.WhenAll(_attachmentSends.Select(row => row.StopAsync())).ConfigureAwait(false);
        await Downloads.DisposeAsync().ConfigureAwait(false);
        if (_transientLoop is not null)
            try
            {
                await _transientLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

        TransientWake.Dispose();
        await _coordinator.DisposeAsync().ConfigureAwait(false);
        _historySelectionLifetime.Dispose();
        _lifetime.Dispose();
    }
}
