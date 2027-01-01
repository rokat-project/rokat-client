using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Projects the authorized channel hierarchy and preserves channel selection.</summary>
public sealed partial class TextChatViewModel
{
    private (ChannelPermission? Server, ChannelPermission? Channel) _highlightPermissions;

    private void RefreshChannels()
    {
        AdministrationPermissions = _coordinator.ServerPermissions;

        RefreshCatalogPermissions();
        OnPropertyChanged(nameof(CanCreateTemporaryRooms));
        var snapshot = _coordinator.Channels;
        if (_channelSnapshot is not null && _channelSnapshot.SequenceEqual(snapshot))
        {
            // Preserve navigation containers when only message or presence state changes.
            RefreshMessagePermissionHighlights();
            RefreshForumSelection();
            RefreshMessages();
            RefreshChannelBadges();
            StartChannelFeatureLoad();
            RefreshManagementSelection();
            return;
        }

        _channelSnapshot = (ChannelSummary[])[.. snapshot];
        RefreshMessagePermissionHighlights();
        RestartSearch();
        var selectedId = SelectedSummary?.Id;
        var selectedTopic = SelectedSummary?.Type == ChannelType.ForumPost
            ? snapshot.FirstOrDefault(x => x.Id == selectedId && x.CanRead)
            : null;
        var managementSelectedId = BeginManagementSelectionRefresh();
        var source = snapshot.Where(channel => channel.Type != ChannelType.ForumPost)
            .OrderBy(channel => channel.Position).ThenBy(channel => channel.Name, StringComparer.CurrentCulture).ToArray();
        RefreshVoiceChannels(source);
        _suppressSelectionActions = true;
        try
        {
            Channels.Clear();
            foreach (var (channel, depth) in Models.Chat.ChannelHierarchy.Order(source))
            {
                var item = new Models.Chat.ChatChannelItem(channel, depth, _coordinator.GetUnread(channel.Id));
                if (item.IsTextChannel) item.SetNotificationsOff(ResolveChannelNotificationMode(channel.Id) == TextNotificationMode.Nothing);
                Channels.Add(item);
            }
            OnPropertyChanged(nameof(VisibleVoiceChannels));
            // Publish the refreshed projection before selecting its new item instances.
            OnPropertyChanged(nameof(TextNavigationChannels));
            var rememberedId = selectedId ??
                               _navigationPreferences.GetLastChannel(ContextKey, SessionContext.ServerAddress);
            var selected = TextChannelSelection.Select(Channels.Select(item => item.Summary), rememberedId,
                _coordinator.StartTextChannelId);
            SelectedChannelItem = selectedTopic is not null
                ? new Models.Chat.ChatChannelItem(selectedTopic, 0, _coordinator.GetUnread(selectedTopic.Id))
                : Channels.FirstOrDefault(item => item.Summary.Id == selected?.Id);
        }
        finally
        {
            _suppressSelectionActions = false;
            EndManagementSelectionRefresh(managementSelectedId);
        }

        if (SelectedSummary?.Id != selectedId) OnSelectedChannelChanged();
        else RefreshSelectedChannelMetadata();

        RefreshChannelBadges();
        OnPropertyChanged(nameof(HasReadableChannels));
        OnPropertyChanged(nameof(EmptyChannelText));
        OnPropertyChanged(nameof(IsAvailable));
    }

    private void RefreshMessagePermissionHighlights()
    {
        var channelPermissions = SelectedSummary is { } selected ? GetEveryoneChannelPermissions(selected.Id) : null;
        var permissions = (EveryoneServerPermissions, channelPermissions);
        if (_highlightPermissions == permissions) return;
        _highlightPermissions = permissions;
        foreach (var message in Messages) message.RefreshPermissionHighlights();
        foreach (var message in HistoryRetention.Retained.Values) message.RefreshPermissionHighlights();
    }

}
