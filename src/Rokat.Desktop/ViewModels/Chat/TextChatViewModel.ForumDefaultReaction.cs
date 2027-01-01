using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns forum default reaction editing and configures its emoji choices.</summary>
public sealed partial class TextChatViewModel
{
    internal EmojiPickerViewModel? CreateForumDefaultReactionPicker()
    {
        if (SelectedSummary is not { } forum ||
            !IsCurrentForumReactionEditor(forum.Id, _forumNavigation.EditorVersion)) return null;

        var forumId = forum.Id;
        var settingsGeneration = _forumNavigation.EditorVersion;
        var picker = EmojiPickerViewModel.CreateForServer(ServerEmojis);
        picker.EmojiSelected += reaction =>
        {
            if (IsCurrentForumReactionEditor(forumId, settingsGeneration)) ForumDefaultReaction = reaction;
        };
        return picker;
    }

    [RelayCommand]
    private void ClearForumDefaultReaction()
    {
        if (SelectedSummary is { } forum && IsCurrentForumReactionEditor(forum.Id, _forumNavigation.EditorVersion))
            ForumDefaultReaction = string.Empty;
    }

    private bool IsCurrentForumReactionEditor(Guid forumId, long settingsGeneration)
    {
        return !_lifetimeToken.IsCancellationRequested && IsForumSettingsOpen && CanEditForumSettingsForm &&
               SelectedSummary?.Id == forumId && _forumSettings?.ForumId == forumId &&
               _forumNavigation.EditorVersion == settingsGeneration && _coordinator.IsChannelReadable(forumId);
    }
}
