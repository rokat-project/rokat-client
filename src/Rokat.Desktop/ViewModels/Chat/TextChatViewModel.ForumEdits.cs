using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks changes to open forum settings and topic editors independently of server updates.</summary>
public sealed partial class TextChatViewModel
{
    private sealed record ForumSettingsEdit(string Guidelines, string Tags, int Sort, string Reaction, int Archive);
    private sealed record ForumTopicEdit(string Title, string[] Tags, string CustomTag, ForumThumbnailChoice? Thumbnail);
    private ForumSettingsEdit? _forumSettingsEdit;
    private ForumTopicEdit? _forumTopicEdit;
    private bool _waitingForForumEditorExit;

    private ForumSettingsEdit CaptureForumSettingsEdit() => new(ForumGuidelinesDraft, ForumAvailableTagsDraft,
        ForumDefaultSortIndex, ForumDefaultReaction, ForumDefaultArchiveMinutes);

    private ForumTopicEdit CaptureForumTopicEdit() =>
        new(ForumPostTitle, [.. ForumPostEditTags], ForumPostCustomTagDraft, ForumThumbnail);

    private bool MatchesForumTopicEdit(ForumTopicEdit edit) =>
        ForumPostTitle == edit.Title && ForumPostEditTags.SequenceEqual(edit.Tags) &&
        ForumPostCustomTagDraft == edit.CustomTag && ForumThumbnail == edit.Thumbnail;

    internal bool HasUnsavedForumEdit =>
        IsForumSettingsOpen && _forumSettingsEdit is { } settings && CaptureForumSettingsEdit() != settings ||
        IsForumPostEditorOpen && _forumTopicEdit is { } topic && !MatchesForumTopicEdit(topic);

    internal void DiscardForumEdit()
    {
        IsForumSettingsOpen = false;
        IsForumPostEditorOpen = false;
        _forumSettingsEdit = null;
        _forumTopicEdit = null;
    }

    private bool DeferForumEditorExit(Action resume)
    {
        if (_waitingForForumEditorExit) return true;
        Task Pending() => UnsavedChangesPrompt.WaitForSavesAsync(SaveForumSettingsCommand, SaveForumPostCommand);
        if (Pending().IsCompleted) return false;
        var channel = SelectedSummary?.Id;
        var navigation = _forumNavigation.Version;
        var editor = _forumNavigation.EditorVersion;
        _waitingForForumEditorExit = true;
        StartBackgroundOperation(async () =>
        {
            try
            {
                await UnsavedChangesPrompt.WaitUntilIdleAsync(Pending);
            }
            finally
            {
                _waitingForForumEditorExit = false;
            }

            if (!_lifetimeToken.IsCancellationRequested && SelectedSummary?.Id == channel &&
                _forumNavigation.Version == navigation && _forumNavigation.EditorVersion == editor)
                resume();
        });
        return true;
    }

    private bool RequestForumEditDiscard(Action discard)
    {
        if (!HasUnsavedForumEdit) return false;
        var selected = SelectedSummary?.Id;
        var editor = _forumNavigation.EditorVersion;
        var matches = CaptureEditorGuard();
        UnsavedChanges.Request([new ChangedSection(TextValue.Resource("UnsavedForumEdit"))], () =>
        {
            if (SelectedSummary?.Id == selected && _forumNavigation.EditorVersion == editor && matches()) discard();
        }, this);
        return true;
    }
}
