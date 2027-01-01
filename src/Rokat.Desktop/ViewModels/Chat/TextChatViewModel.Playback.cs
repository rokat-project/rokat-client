using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Binds video range reads to the current conversation, profile lifetime and original attachment identity.</summary>
public sealed partial class TextChatViewModel
{
    public Func<FileAttachmentDto, CancellationToken, Task<Stream>> ReadAttachmentVideo { get; }
    public Func<FileAttachmentDto, CancellationToken, Task<AudioPreview>> ReadAttachmentAudio =>
        _playbackReader.ReadAttachmentAudioAsync;
    public Func<FileAttachmentDto, int?, Stream, CancellationToken, Task> ReadAttachmentContent { get; }

    private readonly AttachmentPlaybackReader _playbackReader;

    private Task<Stream> OpenAttachmentVideoAsync(FileAttachmentDto attachment, CancellationToken cancellationToken) =>
        _playbackReader.OpenAttachmentVideoAsync(attachment, cancellationToken);

    public Task ReadAttachmentContentAsync(FileAttachmentDto attachment, int? lines, Stream destination,
        CancellationToken cancellationToken) =>
        _playbackReader.ReadAttachmentContentAsync(attachment, lines, destination, cancellationToken);

    private bool CanReadPlayback(FileAttachmentDto attachment, Guid? channel, bool video) =>
        !attachment.IsUnavailable && CanDownloadAttachments && SelectedSummary?.Id == channel &&
        Messages.Any(row => !row.IsDeleted && row.Message.ChannelId == channel &&
            row.Attachments.Any(item => item.AttachmentId == attachment.AttachmentId &&
                item.FileId == attachment.FileId && !item.IsUnavailable && (video || item.Size == attachment.Size)));
}
