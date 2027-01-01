using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Shows the session's saved topic draft in its forum list.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty]
    public partial bool IsForumListDraftDeleteRequested { get; set; }

    public bool HasForumListDraft => IsForumListContentVisible && _forumSelection is { } id &&
                                     SelectedSummary?.Id == id && _forumDrafts.Read(id) is not null;

    public bool HasForumDraftContent => !string.IsNullOrWhiteSpace(ForumDraftTitle) ||
        !string.IsNullOrWhiteSpace(ForumDraftContent) || ForumDraftFiles.Count > 0 ||
        ForumDraftTags.Count > 0 || !string.IsNullOrWhiteSpace(ForumCustomTagDraft);

    public TextValue ForumListDraftLabel => TextValue.Raw(
        string.IsNullOrWhiteSpace(ForumDraftTitle) ? "—" : ForumDraftTitle.Trim());

    private void NotifyForumListDraft()
    {
        OnPropertyChanged(nameof(HasForumListDraft));
        OnPropertyChanged(nameof(HasForumDraftContent));
        OnPropertyChanged(nameof(ForumListDraftLabel));
    }

    [RelayCommand]
    private void ContinueForumListDraft()
    {
        if (!CanCreateForumPost || !HasForumListDraft) return;
        IsForumListDraftDeleteRequested = false;
        IsForumComposerOpen = true;
    }

    [RelayCommand]
    private void RequestDeleteForumListDraft()
    {
        if (!HasForumListDraft || IsForumBusy) return;
        IsForumListDraftDeleteRequested = true;
    }

    [RelayCommand]
    private void CancelDeleteForumListDraft() => IsForumListDraftDeleteRequested = false;

    [RelayCommand]
    private void DeleteForumListDraft()
    {
        if (!IsForumListDraftDeleteRequested || !HasForumListDraft || IsForumBusy ||
            _forumSelection is not { } forum || SelectedSummary?.Id != forum) return;
        DiscardForumDraft(forum);
    }
}
