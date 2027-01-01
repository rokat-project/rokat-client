using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Confirms removal of the currently open poll or forum draft.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPollDraftDiscardRequested))]
    private partial PollDraftState? PollToDiscard { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsForumDraftDiscardRequested), nameof(CanPublishForumDraft))]
    private partial Guid? ForumToDiscard { get; set; }

    public bool IsPollDraftDiscardRequested => PollToDiscard is not null;
    public bool IsForumDraftDiscardRequested => ForumToDiscard.HasValue;

    partial void OnIsPollComposerOpenChanged(bool value)
    {
        if (value) return;
        CancelPollDraftDiscard();
        if (_activePollState is not { Draft.HasChanges: false }) return;
        PollDraft = null;
        _activePollState = null;
        _activePollChannel = null;
    }

    [RelayCommand]
    private void RequestPollDraftDiscard()
    {
        if (!IsPollComposerOpen || IsCreatingPoll || SelectedSummary is not { } channel ||
            !_pollDrafts.TryGet(channel.Id, out var state) || !ReferenceEquals(PollDraft, state.Draft)) return;
        PollToDiscard = state;
    }

    [RelayCommand]
    private void ConfirmPollDraftDiscard()
    {
        if (PollToDiscard is not { } state || !IsPollComposerOpen || IsCreatingPoll ||
            SelectedSummary is not { } channel || !_pollDrafts.IsCurrent(channel.Id, state) ||
            !ReferenceEquals(PollDraft, state.Draft)) return;
        _pollDrafts.Remove(channel.Id, out _);
        IsPollComposerOpen = false;
        PollDraft = null;
        _activePollState = null;
        _activePollChannel = null;
        OnPropertyChanged(nameof(PollComposerLabel));
        PollErrorText = string.Empty;
    }

    [RelayCommand]
    private void CancelPollDraftDiscard() => PollToDiscard = null;

    [RelayCommand]
    private void RequestForumDraftDiscard()
    {
        if (!IsForumComposerOpen || !HasForumDraftContent || IsForumBusy || _forumSelection is not { } forum ||
            SelectedSummary?.Id != forum) return;
        ForumToDiscard = forum;
    }

    [RelayCommand]
    private void CancelForumDraftDiscard() => ForumToDiscard = null;

    [RelayCommand]
    private void ConfirmForumDraftDiscard()
    {
        if (ForumToDiscard is not { } forum || !IsForumComposerOpen || IsForumBusy ||
            _forumSelection != forum || SelectedSummary?.Id != forum) return;
        DiscardForumDraft(forum);
    }

    private void DiscardForumDraft(Guid forum)
    {
        _restoringForumDraft = true;
        try
        {
            ForumDraftTitle = string.Empty;
            ForumDraftContent = string.Empty;
            RestoreForumTagDraft([], null);
            ForumDraftFiles.Clear();
        }
        finally { _restoringForumDraft = false; }
        _forumDrafts.Remove(forum);
        _forumSubmissions.Remove(forum);
        IsForumListDraftDeleteRequested = false;
        if (IsForumComposerOpen) IsForumComposerOpen = false;
        else
        {
            _forumAttachmentComposerGeneration++;
            NotifyForumListDraft();
        }
    }
}
