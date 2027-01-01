using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Retains one immutable topic publication and its upload checkpoints across uncertain retries.</summary>
public sealed class ForumPostSubmission
{
    private readonly Func<CreateForumPostRequest, CancellationToken, Task<ForumPostDto>> _publish;
    private readonly TextAttachmentSend? _attachments;
    private readonly CreateForumPostRequest _request;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ForumPostSubmission(Guid forumId, string title, string content,
        IReadOnlyList<FileAttachmentDraft> files, FileTransferCoordinator? uploads,
        Func<CreateForumPostRequest, CancellationToken, Task<ForumPostDto>> publish,
        IReadOnlyList<string>? tags = null)
    {
        Title = title;
        Content = content;
        Tags = Array.AsReadOnly([.. tags ?? []]);
        Files = Array.AsReadOnly([.. files]);
        _publish = publish;
        _request = new CreateForumPostRequest(Guid.NewGuid(), title, content, [], Guid.NewGuid(), Tags);
        if (Files.Count == 0) return;

        if (uploads is null) throw new InvalidOperationException("Attachments are unavailable.");
        _attachments = new TextAttachmentSend(forumId, content, null, Files, uploads,
            async (message, token) =>
            {
                Result = await _publish(_request with { AttachmentIds = message.AttachmentIds }, token)
                    .ConfigureAwait(false);
            });
    }

    public string Title { get; }
    public string Content { get; }
    public IReadOnlyList<string> Tags { get; }
    public IReadOnlyList<FileAttachmentDraft> Files { get; }
    private ForumPostDto? Result { get; set; }
    public bool HasActiveFileTransfer => _attachments?.State is TextAttachmentSendState.Uploading
        or TextAttachmentSendState.Publishing;

    public async Task<ForumPostDto> SubmitAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Result is not null) return Result;
            if (_attachments is null)
            {
                Result = await _publish(_request, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _attachments.SendAsync(cancellationToken).ConfigureAwait(false);
                if (Result is null) throw _attachments.Failure ?? new AppApiException(AppApiError.RequestFailed);
            }

            return Result;
        }
        finally
        {
            _gate.Release();
        }
    }
}
