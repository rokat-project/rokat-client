using Avalonia.Threading;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Shell;

public sealed partial class MainWindowViewModel
{
    private readonly NetworkServerProfiles _networkProfiles;

    async Task<NetworkLocalProfile> INetworkProjection.CaptureAsync(IReadOnlyList<NetworkSession> sessions,
        CancellationToken token)
    {
        var local = await Dispatcher.UIThread.InvokeAsync(() => new NetworkLocalProfile(
            DesktopNetworkProfile.Capture(_localProfile.Snapshot), DesktopNetworkProfile.Capture(ShellPreferences)));
        return await _networkProfiles.CaptureAsync(local, sessions, token).ConfigureAwait(false);
    }

    Task<long?> INetworkProjection.RestoreServerCardAsync(NetworkSession session, NetworkProfileCard current,
        NetworkProfileCard saved, CancellationToken token) =>
        _networkProfiles.RestoreServerCardAsync(session, current, saved, token);

    async Task INetworkProjection.ApplyAsync(NetworkDocument document, NetworkLocalProfile? before,
        IReadOnlyList<StoredServerContext> changed, CancellationToken token)
    {
        if (_contextManager is not null)
            await _contextManager.ApplyNetworkProjectionAsync(changed, token).ConfigureAwait(false);
        var card = document.Card(null);
        var appearance = document.Appearance();
        if (card is not null)
            await _localProfile.ApplyNetworkCardAsync(card, before?.Card, token).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (appearance is not null)
            {
                var disabledFeeds = ShellPreferences.NewsFeedDisabledServerInstanceIds;
                DesktopNetworkProfile.Apply(ShellPreferences, appearance, before?.Appearance);
                if (!disabledFeeds.SetEquals(ShellPreferences.NewsFeedDisabledServerInstanceIds))
                    RefreshNewsSubscriptions();
                CatalogViewModeValue = ShellPreferences.CatalogCardsView ? 1 : 0;
                foreach (var change in new[] { DesktopAppearanceChange.Theme, DesktopAppearanceChange.CornerRadius,
                             DesktopAppearanceChange.Animations, DesktopAppearanceChange.AutomaticScaling,
                             DesktopAppearanceChange.Readability })
                    NotifyAppearanceChanged(change);
                if (InterfaceSettings is not null)
                    InterfaceSettings = new InterfaceSettingsViewModel(ShellPreferences, NotifyAppearanceChanged);
            }
            if (card is null) return;
            Nickname = _localProfile.DisplayName;
            if (ProfileEditor is { HasChanges: false, IsBusy: false }) ProfileEditor.Load(_localProfile.Snapshot);
            RefreshSelectedPresence();
            ApplyPresenceNotificationPolicy();
            await ReloadLocalAvatarAsync();
            RefreshProfilePresentation();
        });
    }
}
