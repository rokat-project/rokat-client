using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reads link metadata and images through the server within the current message and access scope.</summary>
public sealed partial class TextChatViewModel : ILinkPreviewSource
{
    private readonly LinkPreviewReader _linkPreviewReader;

    public Task<IReadOnlyList<LinkPreviewDto>> ReadLinkPreviewsAsync(MessageDto message,
        CancellationToken cancellationToken) =>
        _linkPreviewReader.ReadLinkPreviewsAsync(message, cancellationToken);

    public Task<byte[]?> ReadLinkPreviewImageAsync(MessageDto message, int index, string url,
        CancellationToken cancellationToken) =>
        _linkPreviewReader.ReadLinkPreviewImageAsync(message, index, url, cancellationToken);

    private void RequireLinkPreviewAccess(MessageDto message)
    {
        if (_lifetimeToken.IsCancellationRequested || !CanDownloadAttachments ||
            SelectedSummary?.Id != message.ChannelId ||
            !Messages.Any(row => row is { IsOutgoing: false, IsDeleted: false } &&
                                 row.Message.MessageId == message.MessageId &&
                                 row.Message.ChannelId == message.ChannelId &&
                                 row.Message.Content == message.Content))
            throw new OperationCanceledException();
    }
}
