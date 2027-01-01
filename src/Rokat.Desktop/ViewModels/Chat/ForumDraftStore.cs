using Rokat.Client.Core.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Retains independent snapshots of unfinished forum posts.</summary>
internal sealed class ForumDraftStore
{
    private readonly Dictionary<Guid, ForumDraft> _drafts = [];

    public ForumDraft? Read(Guid forumId) => _drafts.GetValueOrDefault(forumId);

    public void Save(Guid forumId, string title, string content, IEnumerable<FileAttachmentDraft> files,
        IEnumerable<string> tags, string customTag) =>
        _drafts[forumId] = new ForumDraft(title, content, (FileAttachmentDraft[])[.. files], (string[])[.. tags], customTag);

    public void Remove(Guid forumId) => _drafts.Remove(forumId);
    public void Clear() => _drafts.Clear();
}

internal sealed record ForumDraft(string Title, string Content, IReadOnlyList<FileAttachmentDraft> Files,
    IReadOnlyList<string> Tags, string CustomTag);
