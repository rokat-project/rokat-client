using System.Buffers.Binary;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Contracts;

namespace Rokat.Client.Core.News;

public sealed record NewsItem(
    Guid Id,
    string Title,
    string Body,
    DateTimeOffset PublishedAtUtc,
    Uri? Link = null,
    ServerNewsDto? Activity = null,
    string? Locale = null);

/// <summary>Reads each news source independently so the caller can merge results and report partial failures.</summary>
public sealed class NewsFeedClient(
    ServerContextManager contexts,
    INewsApi news,
    IImageFileApi images,
    IOfficialNewsSource? officialSource)
{
    private const int MaximumServerActivities = 50;

    public bool HasOfficialSource => officialSource is not null;

    public Task<OfficialNewsReadResult> ReadOfficialResultAsync(string language, CancellationToken cancellationToken) =>
        officialSource?.ReadResultAsync(language, cancellationToken) ??
        Task.FromResult(new OfficialNewsReadResult([], IsCurrent: true));

    public async Task<IReadOnlyList<NewsItem>> ReadServerAsync(ServerContextEntry entry,
        CancellationToken cancellationToken)
    {
        var key = entry.Key;
        var userId = entry.UserId;
        var token = await contexts.GetNewsAccessTokenAsync(entry, cancellationToken).ConfigureAwait(false);
        var items = new List<NewsItem>(MaximumServerActivities);
        long? before = null;
        do
        {
            RequireCurrent(entry, key, userId, cancellationToken);
            var page = await news.ListServerNewsAsync(key.ServerAddress, token, before, cancellationToken)
                .ConfigureAwait(false);
            ValidatePage(page, before);
            items.AddRange(page.Items.Take(MaximumServerActivities - items.Count)
                .Select(CreateItem));
            before = page.NextBefore;
        } while (items.Count < MaximumServerActivities && before.HasValue);

        RequireCurrent(entry, key, userId, cancellationToken);
        return items;
    }

    /// <summary>Reads or revalidates the preview of an attachment from its saved server session.</summary>
    public async Task<ImageFileResponse> ReadAttachmentPreviewAsync(ServerContextEntry entry, Guid attachmentId,
        long maximumBytes, string? entityTag, CancellationToken cancellationToken)
    {
        var key = entry.Key;
        var userId = entry.UserId;
        var token = await contexts.GetNewsAccessTokenAsync(entry, cancellationToken).ConfigureAwait(false);
        RequireCurrent(entry, key, userId, cancellationToken);
        var response = await images.ReadImageFileAsync(key.ServerAddress, token, attachmentId, attachment: true,
            preview: true, maximumBytes, entityTag, cancellationToken).ConfigureAwait(false);
        RequireCurrent(entry, key, userId, cancellationToken);
        return response;
    }

    private static NewsItem CreateItem(ServerNewsDto activity)
    {
        Span<byte> id = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(id, activity.Id);
        // Reserve a stable namespace for server activity keys in the merged stream.
        BinaryPrimitives.WriteUInt64LittleEndian(id[8..], 0x726f6b61746e6577);
        return new NewsItem(new Guid(id), string.Empty, string.Empty, activity.PublishedAtUtc, Activity: activity);
    }

    private static void RequireCurrent(ServerContextEntry entry, ServerContextKey key, Guid userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.UserId != userId || entry.Key != key)
            throw new AppApiException(AppApiError.RequestFailed);
    }

    private static void ValidatePage(ServerNewsPageDto page, long? before)
    {
        if (page.Items is null || page.Items.Count > MaximumServerActivities || page.NextBefore is <= 0 ||
            (before is { } limit && page.NextBefore is { } next && next >= limit) ||
            page.Items.Any(item => item is null || item.Id <= 0 ||
                                   (before is { } cursor && item.Id >= cursor) ||
                                   (page.NextBefore is { } continuation && item.Id < continuation) ||
                                   item.Kind != ServerNewsKind.ChannelPost || item.PublishedAtUtc == default ||
                                   item.ChannelId == Guid.Empty || item.MessageId == Guid.Empty ||
                                   string.IsNullOrWhiteSpace(item.ChannelName) || item.Body is null ||
                                   !HasValidAttachments(item)) ||
            page.Items.Select(item => item.Id).Distinct().Count() != page.Items.Count)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    private static bool HasValidAttachments(ServerNewsDto item) =>
        item.Attachments is not { } attachments ||
        attachments.Count <= FileUploadPolicyDto.MaximumAttachmentsPerMessage &&
        attachments.All(attachment => attachment is { AttachmentId: { } id } && id != Guid.Empty &&
                                      !string.IsNullOrWhiteSpace(attachment.FileName));
}
