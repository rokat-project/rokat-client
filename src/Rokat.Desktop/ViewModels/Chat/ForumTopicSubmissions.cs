using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Retains immutable topic submissions and their upload checkpoints until publication succeeds.</summary>
internal sealed class ForumTopicSubmissions
{
    private readonly Dictionary<Guid, ForumPostSubmission> _pending = [];

    public bool HasActiveTransfer() => _pending.Values.Any(post => post.HasActiveFileTransfer);
    public void Remove(Guid forumId) => _pending.Remove(forumId);
    public void Clear() => _pending.Clear();
    public bool IsCurrent(Guid forumId, ForumPostSubmission submission) =>
        ReferenceEquals(_pending.GetValueOrDefault(forumId), submission);

    public ForumPostSubmission GetOrCreate(Guid forumId, string title, string content,
        IReadOnlyList<FileAttachmentDraft> files, IReadOnlyList<string> tags, FileTransferCoordinator transfers,
        Func<CreateForumPostRequest, CancellationToken, Task<ForumPostDto>> publish)
    {
        if (_pending.TryGetValue(forumId, out var previous) && previous.Title == title &&
            previous.Content == content && previous.Tags.SequenceEqual(tags) && previous.Files.SequenceEqual(files))
            return previous;

        var submission = new ForumPostSubmission(forumId, title, content, files, transfers, publish, tags);
        _pending[forumId] = submission;
        return submission;
    }

    public static bool IsValid(string title, string content, IReadOnlyList<FileAttachmentDraft> files) =>
        title.EnumerateRunes().Count() is >= 1 and <= 100 && !title.Any(char.IsControl) &&
        TextCompositionPolicy.CanSubmit(content, files);
}
