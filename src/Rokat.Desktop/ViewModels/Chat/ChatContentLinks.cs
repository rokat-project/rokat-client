using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Builds readable chat links and resolves incoming links against fresh server permissions.</summary>
internal sealed class ChatContentLinks(ITextChannelApi text, IForumApi forums, ChatReadContext context,
    TextChannelCoordinator coordinator)
{
    public async Task<(ChannelSummary Channel, ForumPostDto? Post, ForumSettingsDto? Settings)?> ResolveAsync(ContentLink link,
        Func<bool> isCurrent, CancellationToken token)
    {
        if (link.ServerAddress != context.Address || !isCurrent()) return null;
        // A visible row can outlive a role change. Read the current profile's permissions first.
        var snapshot = await text.GetBootstrapAsync(context.Address, context.AccessToken, token);
        if (!isCurrent()) return null;
        if (snapshot.InstanceId != context.InstanceId || snapshot.UserId != context.UserId)
            throw new AppApiException(AppApiError.InvalidResponse);
        var targetId = link.ForumId ?? link.ChannelId;
        var channel = snapshot.Channels.FirstOrDefault(item => item.Id == targetId && item.CanRead);
        if (channel is null) return null;

        if (link.MessageId is { } messageId)
        {
            var message = await text.GetMessageAsync(context.Address, context.AccessToken,
                link.ChannelId, messageId, token);
            if (!isCurrent() || message.ChannelId != link.ChannelId || message.MessageId != messageId ||
                message.IsDeleted) return null;
        }

        if (link.ForumId is { } forumId)
        {
            if (channel.Type != ChannelType.Forum ||
                !channel.Permissions.HasFlag(ChannelPermission.ReadForumHistory)) return null;
            var post = await forums.GetForumPostAsync(context.Address, context.AccessToken, link.ChannelId, token);
            if (!isCurrent() || post.ForumId != forumId || post.Id != link.ChannelId || !post.Scope.CanRead)
                return null;
            var settings = await forums.GetForumAsync(context.Address, context.AccessToken, forumId, token);
            return isCurrent() ? (channel, post, settings) : null;
        }

        if (channel.Type == ChannelType.Forum)
        {
            if (link.MessageId.HasValue) throw new AppApiException(AppApiError.InvalidResponse);
            await forums.GetForumAsync(context.Address, context.AccessToken, channel.Id, token);
        }
        else if (channel.Type == ChannelType.Text || channel.IsTemporary)
        {
            // Confirm access even if the coordinator has cached history for this channel.
            await text.GetHistoryAsync(context.Address, context.AccessToken, channel.Id, limit: 1, cancellationToken: token);
        }
        else return null;

        return isCurrent() && coordinator.IsChannelReadable(channel.Id) ? (channel, null, null) : null;
    }

    public string? GetChannelLink(ChannelSummary channel)
    {
        return CanCopyChannelLink(channel)
            ? ContentLinkParser.Build(new ContentLink(context.Address, channel.Id,
                channel.Type == ChannelType.ForumPost ? channel.CategoryId : null, Label: channel.Name,
                IsVoiceChannel: channel.Type == ChannelType.Voice))
            : null;
    }

    internal bool CanCopyChannelLink(ChannelSummary channel) =>
        channel.CanRead && channel.Type != ChannelType.Category && coordinator.IsChannelReadable(channel.Id);

    public string? GetMessageLink(ChatMessageItem item, ChannelSummary? selected)
    {
        if (item.IsOutgoing || item.IsDeleted || item.Message.MessageId == Guid.Empty) return null;
        var channel = selected?.Id == item.Message.ChannelId
            ? selected
            : coordinator.Channels.FirstOrDefault(value => value.Id == item.Message.ChannelId);
        if (channel is not { CanRead: true }) return null;
        return ContentLinkParser.Build(new ContentLink(context.Address, channel.Id,
            channel.Type == ChannelType.ForumPost ? channel.CategoryId : null,
            item.Message.MessageId, channel.Name));
    }

    public string? GetForumPostLink(ForumPostItem item, ChannelSummary? selected)
    {
        return selected is { Type: ChannelType.Forum, CanRead: true } &&
               item.Post.ForumId == selected.Id && item.Post.Scope.CanRead && coordinator.IsChannelReadable(selected.Id)
            ? ContentLinkParser.Build(new ContentLink(context.Address, item.Post.Id, item.Post.ForumId,
                Label: item.Title))
            : null;
    }

    public string? GetForumTopicLink(ForumPostDto? current, ChannelSummary? selected)
    {
        return current is not null && selected is { Type: ChannelType.ForumPost, CanRead: true } &&
               selected.Id == current.Id && coordinator.IsChannelReadable(current.Id) && coordinator.IsChannelReadable(current.ForumId)
            ? ContentLinkParser.Build(new ContentLink(context.Address, current.Id, current.ForumId, Label: current.Title))
            : null;
    }
}
