namespace Rokat.Client.Core.Text;

/// <summary>Selects the remembered channel, server starter or first readable text channel in visible order.</summary>
public static class TextChannelSelection
{
    public static ChannelSummary? Select(IEnumerable<ChannelSummary> visibleChannels, Guid? lastChannelId,
        Guid? startChannelId)
    {
        ArgumentNullException.ThrowIfNull(visibleChannels);
        var readable = visibleChannels.Where(channel =>
                (channel.Type is ChannelType.Text or ChannelType.Forum || channel.IsTemporary) && channel.CanRead)
            .ToArray();
        return readable.FirstOrDefault(channel => channel.Id == lastChannelId) ??
               readable.FirstOrDefault(channel => channel.Id == startChannelId) ?? readable.FirstOrDefault();
    }
}
