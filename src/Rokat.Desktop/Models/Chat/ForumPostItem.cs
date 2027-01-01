using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents a forum topic row, its tags and up to five ordered participants, and opens the existing chat surface.</summary>
public sealed class ForumPostItem : ObservableObject
{
    public ForumPostItem(ForumPostDto post, long unread, Func<ForumPostDto, Task> open,
        ProfileSession? profile = null)
    {
        Post = post;
        ActivityText = DescribeActivity();
        Preview = post.FirstMessage?.IsDeleted == false
            ? SafeMarkdownRenderer.ToPlainText(post.FirstMessage.Content ?? string.Empty)
            : string.Empty;
        UnreadCount = unread;
        OpenCommand = new AsyncRelayCommand(() => open(Post));
        Participants = (ForumParticipantItem[])[.. (post.Participants ?? []).Take(5)
            .Select(participant => new ForumParticipantItem(participant, profile))];
    }

    public ForumPostDto Post { get; }
    public string Title => Post.Title;

    public string Preview { get; }

    public string Activity => Post.LastActivityAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);

    public TextValue ActivityText { get; private set; }

    internal void RefreshActivity()
    {
        var text = DescribeActivity();
        if (TextValue.ContentEquals(ActivityText, text)) return;
        ActivityText = text;
        OnPropertyChanged(nameof(ActivityText));
    }

    private TextValue DescribeActivity()
    {
            var elapsed = DateTimeOffset.UtcNow - Post.LastActivityAt;
            return elapsed.TotalMinutes < 1 ? TextValue.Resource("ForumActivityNow")
                : elapsed.TotalHours < 1 ? TextValue.Resource("UiMinutes", (int)elapsed.TotalMinutes)
                : elapsed.TotalDays < 1 ? TextValue.Resource("UiHours", (int)elapsed.TotalHours)
                : elapsed.TotalDays < 30 ? TextValue.Resource("ForumActivityDays", (int)elapsed.TotalDays)
                : TextValue.Raw(Post.LastActivityAt.ToLocalTime().ToString("d MMM", System.Globalization.CultureInfo.CurrentCulture));
    }

    private bool HasPreview => !string.IsNullOrWhiteSpace(Preview);
    public bool ShowPreview => IsPinned && HasPreview;
    public IReadOnlyList<string> Tags => Post.Tags ?? [];
    public bool HasTags => Tags.Count > 0;
    public IReadOnlyList<ForumParticipantItem> Participants { get; }
    private int ReplyCount => Post.ReplyCount;
    private int ViewCount => Post.ViewCount;
    public TextValue ReplyCountDisplay => CompactCount(ReplyCount);
    public TextValue ViewCountDisplay => CompactCount(ViewCount);
    public TextValue ReplyCountText => TextValue.Resource("ForumReplyCount", ReplyCount);
    public TextValue ViewCountText => TextValue.Resource("ForumViewCount", ViewCount);
    public bool IsPinned => Post.IsPinned;
    public bool IsLocked => Post.Locked;
    public bool IsArchived => Post.ArchivedAt.HasValue;
    public bool HasStatus => IsPinned || IsLocked || IsArchived;
    public long UnreadCount { get; }
    public bool HasUnread => UnreadCount > 0;
    public TextValue UnreadText => TextValue.Resource("UnreadCount", UnreadCount);
    public FileAttachmentDto? Thumbnail => Post.Thumbnail;
    public bool HasThumbnail => Thumbnail is not null;
    public IAsyncRelayCommand OpenCommand { get; }

    /// <summary>Checks the displayed data without relying on collection reference equality from a new response.</summary>
    internal bool Matches(ForumPostDto post, long unread)
    {
        var previous = Post;
        return UnreadCount == unread &&
               (previous with { FirstMessage = null, Tags = null, Participants = null }) ==
               (post with { FirstMessage = null, Tags = null, Participants = null }) &&
               (previous.Tags ?? []).SequenceEqual(post.Tags ?? []) &&
               (previous.Participants ?? []).SequenceEqual(post.Participants ?? []) &&
               previous.FirstMessage?.MessageId == post.FirstMessage?.MessageId &&
               previous.FirstMessage?.Version == post.FirstMessage?.Version &&
               previous.FirstMessage?.IsDeleted == post.FirstMessage?.IsDeleted &&
               previous.FirstMessage?.Content == post.FirstMessage?.Content;
    }

    private static TextValue CompactCount(int value)
    {
        return value switch
        {
            >= 1_000_000 => TextValue.Resource("ForumCountMillions", value / 1_000_000d),
            >= 1_000 => TextValue.Resource("ForumCountThousands", value / 1_000d),
            _ => TextValue.Raw("{0}", value)
        };
    }

    internal void SetProfileSession(ProfileSession? profile)
    {
        foreach (var participant in Participants) participant.SetProfileSession(profile);
    }
}
