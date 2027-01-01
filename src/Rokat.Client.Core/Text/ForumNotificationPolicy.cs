namespace Rokat.Client.Core.Text;

/// <summary>Admits notification navigation using the current parent grant without requiring a previously opened topic.</summary>
public static class ForumNotificationPolicy
{
    public static bool CanActivate(TextNotificationActivation activation, TextContextKey context,
        ForumPostDto post, ChannelSummary? forum, bool parentReadable)
    {
        return activation.Context == context && activation.ChannelId != Guid.Empty && activation.ChannelId == post.Id &&
               post.Scope.Id == post.Id && post.Scope.Type == ChannelType.ForumPost &&
               post.Scope.CategoryId == post.ForumId &&
               post.Scope.CanRead && forum is { Type: ChannelType.Forum, CanRead: true } && forum.Id == post.ForumId &&
               parentReadable &&
               forum.Permissions.HasFlag(ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory);
    }
}
