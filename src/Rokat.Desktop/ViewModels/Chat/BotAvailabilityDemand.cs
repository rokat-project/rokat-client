namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Counts attached controls that require bot availability for each channel.</summary>
internal sealed class BotAvailabilityDemand
{
    private readonly Dictionary<Guid, int> _counts = [];

    public bool Contains(Guid channelId) => _counts.ContainsKey(channelId);

    public void Change(Guid channelId, bool enabled)
    {
        var count = _counts.GetValueOrDefault(channelId) + (enabled ? 1 : -1);
        if (count > 0) _counts[channelId] = count;
        else _counts.Remove(channelId);
    }
}
