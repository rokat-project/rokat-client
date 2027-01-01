namespace Rokat.Client.Core.Text;

/// <summary>Maintains private participant snapshots and removes stale presence after its server expiry.</summary>
public sealed class TextParticipantStore
{
    private readonly Dictionary<Guid, Dictionary<Guid, ChannelParticipantDto>> _channels = new();
    private readonly Dictionary<Guid, long> _generations = new();
    private readonly Lock _gate = new();

    public long GetGeneration(Guid channel)
    {
        lock (_gate)
        {
            return _generations.GetValueOrDefault(channel);
        }
    }

    public void Apply(ChannelParticipantChanged notice)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(notice.ChannelId, out var participants))
                _channels[notice.ChannelId] = participants = new Dictionary<Guid, ChannelParticipantDto>();
            if (!participants.TryGetValue(notice.Participant.UserId, out var previous) ||
                previous.ExpiresAt <= notice.Participant.ExpiresAt)
                participants[notice.Participant.UserId] = notice.Participant;
        }
    }

    public bool TryReplace(ChannelParticipantsResponse snapshot, DateTimeOffset now, long generation)
    {
        lock (_gate)
        {
            if (_generations.GetValueOrDefault(snapshot.ChannelId) != generation) return false;
            var replacement = new Dictionary<Guid, ChannelParticipantDto>();
            foreach (var item in snapshot.Participants.Where(item => item.UserId != Guid.Empty && item.ExpiresAt > now))
            {
                if (!replacement.TryGetValue(item.UserId, out var known) || item.ExpiresAt > known.ExpiresAt)
                    replacement[item.UserId] = item;
            }

            if (_channels.TryGetValue(snapshot.ChannelId, out var current))
                foreach (var item in current.Values.Where(x => x.ExpiresAt > now))
                    if (!replacement.TryGetValue(item.UserId, out var known) || item.ExpiresAt > known.ExpiresAt)
                        replacement[item.UserId] = item;
            _channels[snapshot.ChannelId] = replacement;
            return true;
        }
    }

    public IReadOnlyList<ChannelParticipantDto> Get(Guid channel, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var participants)) return [];
            foreach (var id in participants.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray())
                participants.Remove(id);
            return (ChannelParticipantDto[])[.. participants.Values.OrderBy(x => x.DisplayName, StringComparer.CurrentCulture)];
        }
    }

    public void Clear(Guid channel)
    {
        lock (_gate)
        {
            _generations[channel] = _generations.GetValueOrDefault(channel) + 1;
            _channels.Remove(channel);
        }
    }
}
