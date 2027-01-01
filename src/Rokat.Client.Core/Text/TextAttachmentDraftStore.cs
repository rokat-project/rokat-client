using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.Text;

/// <summary>Stores immutable attachment draft snapshots in memory, isolated by server instance, profile, and channel.</summary>
public sealed class TextAttachmentDraftStore
{
    private readonly
        System.Collections.Concurrent.ConcurrentDictionary<(TextContextKey Context, Guid ChannelId),
            IReadOnlyList<FileAttachmentDraft>> _drafts = new();

    public IReadOnlyList<FileAttachmentDraft> Get(TextContextKey context, Guid channelId)
    {
        ValidateKey(context, channelId);
        return _drafts.TryGetValue((context, channelId), out var attachments) ? attachments : [];
    }

    public void Set(TextContextKey context, Guid channelId, IEnumerable<FileAttachmentDraft>? attachments)
    {
        ValidateKey(context, channelId);
        var snapshot = attachments?.ToArray() ?? [];
        if (snapshot.Any(attachment => attachment is null))
            throw new ArgumentException("An attachment draft cannot be null.", nameof(attachments));
        if (snapshot.Length == 0) _drafts.TryRemove((context, channelId), out _);
        else _drafts[(context, channelId)] = Array.AsReadOnly(snapshot);
    }

    public void Clear(TextContextKey context, Guid channelId)
    {
        ValidateKey(context, channelId);
        _drafts.TryRemove((context, channelId), out _);
    }

    private static void ValidateKey(TextContextKey context, Guid channelId)
    {
        if (context.InstanceId == Guid.Empty || context.ProfileId == Guid.Empty)
            throw new ArgumentException("A server instance and profile are required.", nameof(context));
        if (channelId == Guid.Empty) throw new ArgumentException("Channel id is required.", nameof(channelId));
    }
}
