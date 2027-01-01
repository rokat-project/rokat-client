using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Offers the configured first-message reaction without casting an automatic vote.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForumSuggestedReaction))]
    public partial string ForumSuggestedReaction { get; private set; } = string.Empty;

    public bool HasForumSuggestedReaction => IsForumTopic && !IsForumTopicArchived &&
                                             !string.IsNullOrWhiteSpace(ForumSuggestedReaction) &&
                                             _selectedForumPost?.FirstMessage?.IsDeleted == false;

    public bool CanAddForumSuggestedReaction => HasForumSuggestedReaction && !IsMemberTimedOut && !IsForumBusy &&
                                                _selectedForumPost is { } post &&
                                                !IsForumMessageContentReadOnly(post.Id) &&
                                                post.Scope.Permissions.HasFlag(ChannelPermission.AddReactions);

    [RelayCommand]
    private Task AddForumSuggestedReactionAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (!HasForumSuggestedReaction || IsMemberTimedOut || _selectedForumPost is not { } post ||
                IsForumMessageContentReadOnly(post.Id) ||
                !post.Scope.Permissions.HasFlag(ChannelPermission.AddReactions)) return;
            await _coordinator.AddReactionAsync(post.Id, post.FirstMessageId, ForumSuggestedReaction,
                cancellationToken: _lifetimeToken);
        });
    }
}
