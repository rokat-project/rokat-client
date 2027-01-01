using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Stops server sessions and releases desktop shell resources.</summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Stops background connections while preserving enabled sessions for the next process.</summary>
    public async Task ExitAsync()
    {
        try
        {
            try
            {
                await StopShellServicesAsync().ConfigureAwait(true);
            }
            finally
            {
                // A voice or overlay cleanup failure must not orphan a pending server change.
                if (!_lifetime.IsCancellationRequested) await _lifetime.CancelAsync();
                await StopServerSessionsAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            // A rejected or removed session can still be writing files after leaving _chats.
            await Task.WhenAll(Task.WhenAll(_closingChats), ShellPreferences.FlushAsync(), ProfileAnimationSave,
                _contextManager?.WaitForPendingLogoutsAsync() ?? Task.CompletedTask).ConfigureAwait(true);
        }
    }

    private async Task StopShellServicesAsync()
    {
        UnsavedChanges.Cancel();
        SetClipboardTextProvider(null);
        SetClipboardTextWriter(null);
        SetChannelLinkClipboardWriter(null);
        DiagnosticExportPresenter = null;
        StopGameOverlay();
        if (_gameOverlay is not null) await _gameOverlay.DisposeAsync().ConfigureAwait(true);
        await FlushServerSetupsAsync();
        _notificationRouting?.Bind(null);
        await _lifetime.CancelAsync();
        await StopNetworkAsync();
        await StopDirectMessagesAsync().ConfigureAwait(true);
        if (Voice is not null) await Voice.DisposeAsync().ConfigureAwait(true);
        ++_localAvatarVersion;
        if (_activityLoop is not null) await _activityLoop.ConfigureAwait(true);
        SelfAvatar.SetImage(null);
    }

    private async Task StopServerSessionsAsync()
    {
        foreach (var chat in _chats.Values) chat.BeginShutdown();
        // The operation holding this gate also owns any not-yet-published chat.
        // Its cancelled work must finish before exit can dispose registered owners.
        await _connectionOperationGate.WaitAsync(CancellationToken.None).ConfigureAwait(true);

        try
        {
            try
            {
                if (_serverSessions is not null) await _serverSessions.JoinAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                _logger.WriteSafeFailure(exception, "DesktopSessionCleanup");
            }

            foreach (var chat in _chats.Values.ToArray())
                try
                {
                    await StopChatAsync(chat.SessionContext).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    _logger.WriteSafeFailure(exception, "DesktopTextCleanup");
                }
        }
        finally
        {
            _connectionOperationGate.Release();
        }
    }

    public void Dispose()
    {
        if (_notificationService is not null) _notificationService.Activated -= OnChatNotificationActivated;
        CancelContentLinkNavigation();
        _chatNavigationMessenger.UnregisterAll(this);
        Strings.CultureMessenger.UnregisterAll(this);
        StopGameOverlay();
        IsTemporaryRoomFormOpen = false;
        ServerDetails.PropertyChanged -= OnServerPanelDetailsChanged;
        ServerDetails.Dispose();
        AddServerForm?.Dispose();
        ConnectionForm?.Dispose();
        _serverInformationDetails?.Dispose();
        _notificationRouting?.Bind(null);
        _lifetime.Cancel();
        _ = StopNetworkAsync();
        DeviceSettings?.Dispose();
        foreach (var entry in _serverSetups.Keys.ToArray()) RetireServerSetup(entry);
        _ = StopDirectMessagesAsync();
        _activityMonitor?.Dispose();
        foreach (var key in _profiles.Keys.ToArray()) RetireProfileSession(key);
        CloseProfileCard();
        ProfileCard.Dispose();
        if (GameActivitySettings is { } games)
        {
            games.PropertyChanged -= OnGameSettingsChanged;
            games.Dispose();
        }
        if (ProfileEditor is { } editor)
        {
            editor.PropertyChanged -= OnProfileEditorChanged;
            editor.Dispose();
        }

        if (ProfilePasswordSettings is not null)
            ProfilePasswordSettings.PropertyChanged -= OnProfilePasswordSettingsChanged;

        SelfAvatar.SetImage(null);
        SelfAvatar.SetContent(null);
        _localAvatarImage?.Dispose();
        _localAvatarImage = null;
        _ = StopGameActivityAsync();
        DisposeShell();
        _lifetime.Cancel();
        // Session owners release themselves after cancellation. Only ExitAsync can await the dispatcher.
        var chats = _chats.Values.ToArray();
        foreach (var chat in chats) DetachChatHandlers(chat);

        _ = DisposeChatsAsync(chats);
        _chats.Clear();
        if (_contextManager is not null)
        {
            _contextManager.ContextAdded -= OnContextAdded;
            _contextManager.ContextRemoved -= OnContextRemoved;
            _contextManager.PropertyChanged -= OnContextManagerPropertyChanged;
            foreach (var entry in _contextManager.Contexts) entry.PropertyChanged -= OnContextEntryChanged;
            _contextManager.Dispose();
        }

        _lifetime.Dispose();
    }

    private async Task DisposeChatsAsync(IEnumerable<Chat.TextChatViewModel> chats)
    {
        foreach (var chat in chats)
            try
            {
                await chat.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.WriteSafeFailure(exception, "TextContextCleanup");
            }
    }

    private async Task DisposeOwnedAsync(IAsyncDisposable resource, string operation)
    {
        try
        {
            await resource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, operation);
        }
    }
}
