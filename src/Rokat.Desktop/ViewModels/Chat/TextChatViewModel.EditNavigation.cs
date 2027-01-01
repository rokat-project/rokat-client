using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Protects changes to message and forum editors when leaving their channel.</summary>
public sealed partial class TextChatViewModel
{
    private long _editNavigationVersion;

    private IEnumerable<ChatMessageItem> MessageEditors => HistoryRetention.ActiveRows;

    internal bool HasUnsavedMessageEdit =>
        MessageEditors.Any(row => row.Message.ChannelId == SelectedSummary?.Id && row.HasEditChanges);

    internal void DiscardMessageEdits()
    {
        var channel = SelectedSummary?.Id;
        foreach (var row in MessageEditors.Where(row => row.Message.ChannelId == channel && row.IsEditing).ToArray())
            row.DiscardEdit();
    }

    internal Task WaitForPendingEditsAsync() =>
        UnsavedChangesPrompt.WaitForSavesAsync(
            [.. MessageEditors.Where(row => row.IsEditing || row.IsBusy).Select(row => row.SaveEditCommand),
                ConfirmMessageDeleteCommand, SaveForumSettingsCommand, SaveForumPostCommand]);

    internal List<ChangedSection> ChangedEditors()
    {
        var sections = new List<ChangedSection>();
        if (HasUnsavedMessageEdit) sections.Add(new ChangedSection(TextValue.Resource("UnsavedMessageEdit")));
        if (HasUnsavedForumEdit) sections.Add(new ChangedSection(TextValue.Resource("UnsavedForumEdit")));
        return sections;
    }

    private void DiscardChannelEditors()
    {
        DiscardMessageEdits();
        DiscardForumEdit();
    }

    private bool TryLeaveMessageOrForumEdit(ChatChannelItem? target)
    {
        if (SelectedSummary?.Id == target?.Summary.Id) return true;
        if (UnsavedChanges.IsOpen) return false;
        var origin = SelectedSummary?.Id;
        var version = ++_editNavigationVersion;
        var pending = WaitForPendingEditsAsync();
        if (!pending.IsCompleted)
        {
            StartBackgroundOperation(async () =>
            {
                await pending;
                if (SelectedSummary?.Id == origin && _editNavigationVersion == version &&
                    (target is null || _coordinator.IsChannelReadable(target.Summary.Id)))
                    SelectedChannelItem = target;
            });
            return false;
        }

        var sections = ChangedEditors();
        if (sections.Count == 0)
        {
            DiscardChannelEditors();
            return true;
        }

        var matches = CaptureEditorGuard();
        UnsavedChanges.Request(sections, () =>
        {
            if (SelectedSummary?.Id != origin || _editNavigationVersion != version || !matches() ||
                target is not null && !_coordinator.IsChannelReadable(target.Summary.Id)) return;
            DiscardChannelEditors();
            SelectedChannelItem = target;
        }, this);
        return false;
    }

    private sealed record EditorLeaveApproval(Guid Target, Guid? Origin, long Version, Func<bool> Matches);

    private Func<bool> CaptureEditorGuard()
    {
        var rows = MessageEditors.Where(row => row.Message.ChannelId == SelectedSummary?.Id && row.IsEditing)
            .Select(row => (Row: row, row.EditText, Attachments: row.EditAttachments.ToArray())).ToArray();
        var settings = IsForumSettingsOpen ? CaptureForumSettingsEdit() : null;
        var topic = IsForumPostEditorOpen ? CaptureForumTopicEdit() : null;
        return () => rows.Length == MessageEditors.Count(row => row.Message.ChannelId == SelectedSummary?.Id && row.IsEditing) &&
            rows.All(entry => entry.Row.IsEditing && entry.Row.EditText == entry.EditText &&
                              entry.Row.EditAttachments.SequenceEqual(entry.Attachments)) &&
            (settings is null ? !IsForumSettingsOpen : IsForumSettingsOpen && CaptureForumSettingsEdit() == settings) &&
            (topic is null ? !IsForumPostEditorOpen : IsForumPostEditorOpen && MatchesForumTopicEdit(topic));
    }

    private bool IsValid(EditorLeaveApproval approval) =>
        SelectedSummary?.Id == approval.Origin && _editNavigationVersion == approval.Version && approval.Matches();

    private void CommitEditorLeave(EditorLeaveApproval approval)
    {
        if (approval.Target != approval.Origin) DiscardChannelEditors();
    }

    private async Task<EditorLeaveApproval?> PrepareToLeaveEditorsAsync(Guid target, Func<bool> isCurrent,
        ConfirmNavigation? confirmNavigation = null)
    {
        if (SelectedSummary?.Id == target)
        {
            if (confirmNavigation is not null && !await confirmNavigation([], isCurrent)) return null;
            return isCurrent() ? new EditorLeaveApproval(target, target, _editNavigationVersion, () => true) : null;
        }
        var origin = SelectedSummary?.Id;
        var version = _editNavigationVersion;
        await UnsavedChangesPrompt.WaitUntilIdleAsync(WaitForPendingEditsAsync);
        if (!isCurrent() || SelectedSummary?.Id != origin || version != _editNavigationVersion) return null;
        var approval = new EditorLeaveApproval(target, origin, version, CaptureEditorGuard());
        var sections = ChangedEditors();
        if (confirmNavigation is not null)
        {
            if (!await confirmNavigation(sections, () => isCurrent() && IsValid(approval))) return null;
        }
        else if (sections.Count != 0 && !await UnsavedChanges.ConfirmAsync(sections, this)) return null;
        return isCurrent() && IsValid(approval) ? approval : null;
    }

    internal async Task<bool> ActivateChannelAsync(Guid channelId, Func<bool> isCurrent,
        ConfirmNavigation confirmNavigation, CancellationToken cancellationToken)
    {
        bool Listed() => Channels.Any(item => item.Summary.Id == channelId && item.IsSelectable);
        if (!Listed())
            return await ActivateForumNotificationAsync(new TextNotificationActivation(ContextKey, channelId),
                isCurrent, cancellationToken, confirmNavigation);

        bool CanActivate() => isCurrent() && _coordinator.IsChannelReadable(channelId) && Listed();
        if (!CanActivate()) return false;
        var approval = await PrepareToLeaveEditorsAsync(channelId, CanActivate, confirmNavigation);
        if (approval is null) return false;
        CommitEditorLeave(approval);
        SelectChannel(channelId);
        return SelectedSummary?.Id == channelId;
    }

    private void RequestCancelMessageEdit(ChatMessageItem row)
    {
        if (!row.IsEditing || row.IsBusy) return;
        if (!row.HasEditChanges)
        {
            row.DiscardEdit();
            return;
        }

        var draft = row.CaptureEdit();
        UnsavedChanges.Request([new ChangedSection(TextValue.Resource("UnsavedMessageEdit"))], () =>
        {
            var current = row.CaptureEdit();
            if (row.IsEditing && !row.IsBusy && current.Text == draft.Text &&
                current.RemovedAttachmentIds.SequenceEqual(draft.RemovedAttachmentIds))
                row.DiscardEdit();
        }, this);
    }
}
