using Rokat.Client.Core.Connections;
using Rokat.Client.Core.News;
using Rokat.Contracts;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Shell;

public delegate Task<ImagePreview.Lease> NewsAttachmentPreviewReader(NewsFeedCard card,
    FileAttachmentDto attachment, AttachmentPreviewSize? size, CancellationToken cancellationToken);

/// <summary>Combines a news item with the name shown for its source in the feed.</summary>
public sealed class NewsFeedCard
{
    private readonly NewsItem _item;

    public NewsFeedCard(NewsItem item, string source, Guid? serverInstanceId = null, Uri? serverAddress = null,
        Guid? serverUserId = null,
        NewsAttachmentPreviewReader? readPreview = null, ServerContextEntry? serverEntry = null)
    {
        _item = item;
        Source = source;
        ServerInstanceId = serverInstanceId;
        ServerAddress = serverAddress;
        ServerUserId = serverUserId;
        ServerEntry = serverEntry;
        Attachments = item.Activity?.Attachments is { } attachments
            ? attachments.Select(attachment => new NewsFeedAttachment(attachment,
                readPreview is null
                    ? null
                    : (file, _, token, size) => readPreview(this, file, size, token))).ToArray()
            : [];
    }

    internal bool Matches(NewsItem item, NewsFeedController.NewsSourceResult source)
    {
        if (!ReferenceEquals(ServerEntry, source.ServerEntry) || ServerAddress != source.ServerAddress ||
            ServerInstanceId != source.InstanceId || ServerUserId != source.ServerUserId || Source != source.Name)
            return false;
        if (_item == item) return true;
        if (item.Activity is not { } next || _item.Activity is not { } current) return false;
        return item with { Activity = next with { Attachments = current.Attachments } } == _item &&
            (next.Attachments ?? []).SequenceEqual(current.Attachments ?? []);
    }

    internal string PreviewCacheScope { get; } = Guid.NewGuid().ToString("N");

    public Guid Id => _item.Id;
    public bool IsOfficial => _item.Activity is null;
    internal string? ContentLocale => _item.Locale;

    public TextValue Title => IsOfficial ? TextValue.Raw(_item.Title) : TextValue.Resource("NewsActivityChannelPostTitle");

    public string BodyText => _item.Activity?.Body ?? _item.Body;
    public bool HasBody => !HasAttachments || !string.IsNullOrWhiteSpace(_item.Activity?.Body);
    public string Source { get; }
    public string SourceInitials => string.Concat(Source.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => System.Globalization.StringInfo.GetNextTextElement(word).ToUpperInvariant()));
    public Guid? ServerInstanceId { get; }
    public Guid? ServerUserId { get; }
    internal ServerContextEntry? ServerEntry { get; }
    public Uri? ServerAddress { get; }
    public DateTimeOffset PublishedAtUtc => _item.PublishedAtUtc;
    public TextValue PublishedText => TextValue.Number(_item.PublishedAtUtc.ToLocalTime(), "g");
    public Uri? Link => _item.Link;
    public bool HasAction => Link is not null || ActivityLink is not null;
    public TextValue ActionLabel => TextValue.Resource(Link is not null ? "NewsOpenArticle" : "UiGoToMessage");
    public TextValue ActionHint => TextValue.Join(" · ", TextValue.Raw(Source), ActionLabel);
    public TextValue? Context => (_item.Activity?.AuthorName, _item.Activity?.ChannelName) switch
    {
        ({ Length: > 0 } author, { Length: > 0 } channel) => TextValue.Raw($"{author} · {channel}"),
        ({ Length: > 0 } author, _) => TextValue.Raw(author),
        (_, { Length: > 0 } channel) => TextValue.Raw(channel),
        _ => null
    };

    public bool HasContext => Context is not null;

    public IReadOnlyList<NewsFeedAttachment> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;

    public ContentLink? ActivityLink =>
        _item.Activity is { } activity && ServerAddress is not null
            ? new ContentLink(ServerAddress, activity.ChannelId, null, activity.MessageId, null)
            : null;
}

public sealed class NewsFeedAttachment(FileAttachmentDto attachment, AttachmentImageReader? readPreview)
{
    public FileAttachmentDto Attachment { get; } = attachment;

    public AttachmentImageReader? ReadPreview { get; } = readPreview;

    internal event Action? ValidationRequested;
    internal void Revalidate() => ValidationRequested?.Invoke();
}
