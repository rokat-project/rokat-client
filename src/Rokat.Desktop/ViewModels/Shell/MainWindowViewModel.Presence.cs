using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Keeps each server profile's visibility separate from this installation's activity.</summary>
public sealed partial class MainWindowViewModel
{
    public Profile.PresenceSelectorViewModel PresenceSelector { get; }
    private long _presenceRevision;
    private readonly Dictionary<TextContextKey, PresenceStatus> _selectedPresences = [];
    private readonly Dictionary<TextContextKey, PresenceStatus> _serverPresence = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ServerContextKey, int>
        _presenceTimeouts = new();

    public PresenceStatus SelfPresence => ActiveContext is { IsConnected: true } entry
        ? _serverPresence.GetValueOrDefault(PresenceKey(entry.Context), _localProfile.SelectedPresence)
        : PresenceStatus.Offline;

    private static TextContextKey PresenceKey(ServerContext context) => new(context.InstanceId, context.UserId);

    private bool IsDoNotDisturb(TextContextKey key) =>
        _selectedPresences.GetValueOrDefault(key, _localProfile.SelectedPresence) == PresenceStatus.DoNotDisturb;

    private void RefreshSelectedPresence()
    {
        var selected = ActiveContext is { IsConnected: true } entry
            ? _selectedPresences.GetValueOrDefault(PresenceKey(entry.Context), _localProfile.SelectedPresence)
            : _localProfile.SelectedPresence;
        PresenceSelector.Synchronize(selected);
        OnPropertyChanged(nameof(UserStatusText));
        OnPropertyChanged(nameof(SelfPresence));
    }

    private async Task SavePresenceAsync(PresenceStatus status)
    {
        if (ActiveContext is not { IsConnected: true } entry)
        {
            await _localProfile.SaveAsync(cancellationToken: _lifetime.Token, selectedPresence: status);
            ApplyPresenceNotificationPolicy();
            return;
        }

        var context = entry.Context;
        var response = await _presenceCoordinator.SetPresenceAsync(context, status, _lifetime.Token);
        // Ignore queued heartbeats whose read began before this explicit change was committed.
        Interlocked.Increment(ref _presenceRevision);
        _presenceCoordinator.SignalChange();
        if (!ReferenceEquals(entry.Context, context) || !entry.IsConnected) throw new OperationCanceledException();
        ApplyServerPresence(context, response);
        if (!ReferenceEquals(ActiveContext, entry)) throw new OperationCanceledException();
        CardSession.ApplyPresence(entry, response.Presence, status);
    }

    private bool IsPresenceActive(ServerContext context) =>
        ClientActivityTracker.Shared.IsActive(
            _presenceTimeouts.GetValueOrDefault(new ServerContextKey(context.InstanceId, context.ServerAddress), 15));

    private void OnPresenceReceived(ServerContext context, PresenceHeartbeatResponse response, long revision)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested || Volatile.Read(ref _presenceRevision) != revision ||
                !Contexts.Any(entry => ReferenceEquals(entry.Context, context) && entry.IsConnected)) return;
            try
            {
                _presenceTimeouts[new ServerContextKey(context.InstanceId, context.ServerAddress)] =
                    response.AwayTimeoutMinutes;
                ApplyServerPresence(context, response);
            }
            catch (Exception exception)
            {
                _logger.WriteSafeFailure(exception, "PresencePreferenceSync");
            }
        });
    }

    private void ApplyServerPresence(ServerContext context, PresenceHeartbeatResponse response)
    {
        var key = PresenceKey(context);
        var changed = !_selectedPresences.TryGetValue(key, out var previous) || previous != response.SelectedPresence;
        var statusChanged = !_serverPresence.TryGetValue(key, out var current) || current != response.Presence;
        _selectedPresences[key] = response.SelectedPresence;
        _serverPresence[key] = response.Presence;
        if (changed)
        {
            ApplyPresenceNotificationPolicy();
            if (_chats.TryGetValue(key, out var chat)) _ = PublishGameAsync(chat);
        }
        if (!ReferenceEquals(ActiveContext?.Context, context) || !(changed || statusChanged)) return;

        RefreshSelectedPresence();
        if (ReferenceEquals(CardSession.Context?.Context, context)) CardSession.Refresh(context.UserId);
    }

    private void ApplyPresenceNotificationPolicy()
    {
        // The notifier and player are shared. Global suppression must not silence an unrelated server.
        var allSilent = _selectedPresences.Count == 0
            ? _localProfile.SelectedPresence == PresenceStatus.DoNotDisturb
            : _selectedPresences.Values.All(value => value == PresenceStatus.DoNotDisturb);
        _notificationService?.SetDoNotDisturb(allSilent);
        _notificationSound?.SetDoNotDisturb(allSilent);
        _directAlerts?.UpdateCall();
        foreach (var (key, chat) in _chats)
        {
            chat.SetDoNotDisturb(IsDoNotDisturb(key));
            ApplyDirectAlertPolicy(chat);
        }
    }
}
