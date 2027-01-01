using Rokat.Client.Core.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Tracks the current owner of each video surface and its voice admission.</summary>
internal sealed class VideoPresenterRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (long Epoch, CurrentVoiceSession? Session)> _entries = new(StringComparer.Ordinal);
    private long _epoch;

    public long Register(string id, CurrentVoiceSession? session)
    {
        lock (_gate)
        {
            var epoch = ++_epoch;
            _entries[id] = (epoch, session);
            return epoch;
        }
    }

    public bool IsCurrent(string id, long epoch)
    {
        lock (_gate) return _entries.TryGetValue(id, out var entry) && entry.Epoch == epoch;
    }

    public void RemoveSnapshots() => RemoveWhere((id, _) => id.StartsWith("snapshot:", StringComparison.Ordinal));

    public void RemoveTrack(string trackId) =>
        RemoveWhere((id, _) => id == "snapshot:" + trackId || id == "remote-video:" + trackId);

    public void RetireSessions(Func<CurrentVoiceSession?, bool> shouldRetire) =>
        RemoveWhere((_, session) => shouldRetire(session));

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    private void RemoveWhere(Func<string, CurrentVoiceSession?, bool> predicate)
    {
        lock (_gate)
        {
            foreach (var id in _entries.Where(entry => predicate(entry.Key, entry.Value.Session))
                         .Select(entry => entry.Key).ToArray())
                _entries.Remove(id);
        }
    }
}
