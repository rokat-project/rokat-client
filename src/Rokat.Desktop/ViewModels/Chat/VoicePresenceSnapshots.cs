namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reconciles voice events with authenticated baselines and rejects older revisions.</summary>
internal sealed class VoicePresenceSnapshots
{
    private readonly Dictionary<Guid, VoiceChannelPresenceDto> _applied = [];
    private readonly Dictionary<Guid, VoiceChannelPresenceDto> _pending = [];
    public Guid Epoch { get; private set; }
    private Guid _pendingEpoch;

    public bool IsAnchored(Guid epoch) => Epoch == epoch;

    public bool Queue(VoiceChannelPresenceDto snapshot)
    {
        var changed = _pendingEpoch != snapshot.Epoch;
        if (changed)
        {
            _pendingEpoch = snapshot.Epoch;
            _pending.Clear();
        }
        if (!_pending.TryGetValue(snapshot.ChannelId, out var pending) || snapshot.Revision > pending.Revision)
            _pending[snapshot.ChannelId] = snapshot;
        return changed;
    }

    public VoiceChannelPresenceDto Apply(VoiceChannelPresenceDto snapshot)
    {
        if (_applied.TryGetValue(snapshot.ChannelId, out var prior) &&
            prior.Epoch == snapshot.Epoch && prior.Revision > snapshot.Revision) return prior;
        return _applied[snapshot.ChannelId] = snapshot;
    }

    public void Anchor(VoicePresenceResponse baseline) =>
        Epoch = baseline.Channels.Count == 0 ? Guid.Empty : baseline.Channels[0].Epoch;

    public VoiceChannelPresenceDto MergePending(VoiceChannelPresenceDto baseline) =>
        _pending.TryGetValue(baseline.ChannelId, out var pending) &&
        pending.Epoch == baseline.Epoch && pending.Revision > baseline.Revision ? pending : baseline;

    public bool TryGet(Guid id, out VoiceChannelPresenceDto? snapshot) => _applied.TryGetValue(id, out snapshot);

    public void Forget(Guid id)
    {
        _applied.Remove(id);
        _pending.Remove(id);
    }

    public void CompleteBaseline()
    {
        _pending.Clear();
        _pendingEpoch = Guid.Empty;
    }

    public void Reset()
    {
        Epoch = Guid.Empty;
        CompleteBaseline();
    }
}
