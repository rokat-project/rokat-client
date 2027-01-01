namespace Rokat.Desktop.Models.Chat;

/// <summary>Orders uncategorized channels first and keeps each category's children in their saved order.</summary>
internal static class ChannelHierarchy
{
    internal static IReadOnlyList<(ChannelSummary Channel, int Depth)> Order(IEnumerable<ChannelSummary> channels) =>
        OrderCore(channels, channel => (channel.Id, channel.CategoryId, channel.Type, channel.Position, channel.Name));

    internal static IReadOnlyList<(ManagedChannelDto Channel, int Depth)> OrderManaged(IEnumerable<ManagedChannelDto> channels) =>
        OrderCore(channels, channel => (channel.Id, channel.ParentId, channel.Type, channel.Position, channel.Name));

    private static IReadOnlyList<(T Channel, int Depth)> OrderCore<T>(IEnumerable<T> channels,
        Func<T, (Guid Id, Guid? Parent, ChannelType Type, int Position, string Name)> describe)
    {
        var ordered = channels.Select(channel => (Channel: channel, Info: describe(channel)))
            .OrderBy(item => item.Info.Position)
            .ThenBy(item => item.Info.Name, StringComparer.CurrentCulture).ToArray();
        var categories = ordered.Where(item => item.Info.Type == ChannelType.Category).ToArray();
        var categoryIds = categories.Select(item => item.Info.Id).ToHashSet();
        var children = ordered.Where(item => item.Info.Type != ChannelType.Category)
            .ToLookup(item => item.Info.Parent is { } parent && categoryIds.Contains(parent) ? parent : (Guid?)null);
        var result = new List<(T, int)>(ordered.Length);
        foreach (var item in children[null]) result.Add((item.Channel, 0));
        foreach (var category in categories)
        {
            result.Add((category.Channel, 0));
            foreach (var child in children[category.Info.Id]) result.Add((child.Channel, 1));
        }
        return result;
    }
}
