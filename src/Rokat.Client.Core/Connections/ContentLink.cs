namespace Rokat.Client.Core.Connections;

public sealed record ContentLink(
    Uri ServerAddress,
    Guid ChannelId,
    Guid? ForumId = null,
    Guid? MessageId = null,
    string? Label = null,
    bool IsVoiceChannel = false);
