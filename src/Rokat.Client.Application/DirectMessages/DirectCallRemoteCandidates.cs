using System.Threading.Channels;
using Rokat.Media.Pion;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Buffers distinct initial ICE candidates and end markers until the remote SDP and Pion are ready.</summary>
internal sealed class DirectCallRemoteCandidates
{
    private readonly Channel<PionDirectIceCandidate> _pending = Channel.CreateBounded<PionDirectIceCandidate>(
        new BoundedChannelOptions(DirectCallSignal.MaximumIceCandidates + 1) { SingleReader = true, SingleWriter = true });
    private readonly HashSet<PionDirectIceCandidate> _seen = [];
    private int _candidateCount;

    internal ChannelReader<PionDirectIceCandidate> Reader => _pending.Reader;

    // The call gate serializes writes. A lost signaling acknowledgment can replay a whole batch.
    internal bool TryWrite(DirectCallSignal signal, string? remoteGeneration)
    {
        var generation = signal.IceUsernameFragment!;
        if (remoteGeneration is not null && generation != remoteGeneration) return true;
        return signal.Kind == DirectCallSignalKind.IceComplete
            ? TryQueue(new PionDirectIceCandidate("", generation))
            : signal.Candidates!.All(value => TryQueue(new PionDirectIceCandidate(value, generation)));
    }

    private bool TryQueue(PionDirectIceCandidate candidate)
    {
        if (_seen.Contains(candidate)) return true;
        var isCandidate = candidate.Candidate.Length != 0;
        if (isCandidate && _candidateCount >= DirectCallSignal.MaximumIceCandidates) return false;
        if (!_pending.Writer.TryWrite(candidate)) return false;
        _seen.Add(candidate);
        if (isCandidate) _candidateCount++;
        return true;
    }
}
