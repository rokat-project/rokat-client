using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reads private result files through their actor-bound result route and fences decoded previews by current conversation access.</summary>
public sealed partial class TextChatViewModel
{
    private readonly BotResultFiles _botFiles;

    internal bool IsBotMessageFileAvailable(Guid resultId, FileAttachmentDto attachment,
        bool requireSelectedChannel = true)
    {
        return !_lifetimeToken.IsCancellationRequested && !attachment.IsUnavailable &&
               BotTransientRows.TryGetValue(resultId, out var row) &&
               _coordinator.IsChannelReadable(row.Message.ChannelId) &&
               _coordinator.GetChannelPermissions(row.Message.ChannelId).HasFlag(ChannelPermission.ViewChannel) &&
               (!requireSelectedChannel || CanDownloadAttachments && row.Message.ChannelId == SelectedSummary?.Id) &&
               BotPrivateMessages.Any(result => result.SourceId == resultId && result.Attachments?.Any(file =>
                   file.FileId == attachment.FileId && file.Size == attachment.Size && !file.IsUnavailable) == true);
    }

    private void RequireBotMessageFile(Guid resultId, FileAttachmentDto attachment, bool requireSelectedChannel = true)
    {
        if (!IsBotMessageFileAvailable(resultId, attachment, requireSelectedChannel))
            throw new OperationCanceledException("The result file is no longer available.");
    }

    public Task ReadBotMessageFileAsync(Guid resultId, FileAttachmentDto attachment, Stream destination,
        IProgress<long>? progress, CancellationToken ct) =>
        _botFiles.ReadBotMessageFileAsync(resultId, attachment, destination, progress, ct);

    public Task<ImagePreview.Lease> ReadBotMessageImageAsync(Guid resultId, FileAttachmentDto attachment,
        bool preview, CancellationToken ct, AttachmentPreviewSize? size = null) =>
        _botFiles.ReadBotMessageImageAsync(resultId, attachment, preview, ct, size);

    public Task<Stream> OpenBotMessageVideoAsync(Guid resultId, FileAttachmentDto attachment, CancellationToken ct) =>
        _botFiles.OpenBotMessageVideoAsync(resultId, attachment, ct);

    public Task<AudioPreview> ReadBotMessageAudioAsync(Guid resultId, FileAttachmentDto attachment, CancellationToken ct) =>
        _botFiles.ReadBotMessageAudioAsync(resultId, attachment, ct);

    public Task ReadBotMessageContentAsync(Guid resultId, FileAttachmentDto attachment, int? lines,
        Stream destination, CancellationToken ct) =>
        _botFiles.ReadBotMessageContentAsync(resultId, attachment, lines, destination, ct);
}
