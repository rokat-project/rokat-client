using System.Diagnostics;

namespace Rokat.Media.Pion.Tracks;

/// <summary>Reorders a small Opus packet window and schedules playout for each 20 ms frame.</summary>
internal sealed class PionAudioJitterBuffer
{
    internal const int Capacity = 12;
    private const int MaximumConcealedPackets = 2;
    private static readonly long PacketInterval = Stopwatch.Frequency / 50;
    private static readonly long PlayoutDelay = PacketInterval * 2;
    private static readonly long MaximumPlayoutDelay = PacketInterval * 4;
    private static readonly long BurstInterval = Stopwatch.Frequency / 500;
    private static readonly long ContinuousGapLimit = PacketInterval * 13;
    private static readonly long ReorderGrace = PacketInterval;
    private static readonly long MaximumLag = PacketInterval * 16;
    private static readonly long IdleInterval = PacketInterval * 5;
    private const long AudioFrameTicks = TimeSpan.TicksPerSecond / 50;
    private readonly Dictionary<ushort, byte[]> _packets = new(Capacity);
    private ushort _expected;
    private ushort _lastSequence;
    private long _lastArrival;
    private long _nextPlayout;
    private long _playoutDelay = PlayoutDelay;
    private long? _gapSince;
    private long _nextAudioTimestampTicks;
    private int _concealedPackets;
    private int _pendingResetGapPackets;
    private int _burstPackets;
    private int _stablePackets;
    private long _nextSilenceProbe;
    private bool _started;
    private bool _hasPlayed;
    private bool _hasAudioTimestamp;
    private bool _resetDecoder;
    private bool _recoveringReserve;

    public bool HasPackets => _packets.Count != 0;

    public void Add(ushort sequence, byte[] packet, long arrival)
    {
        var interarrival = _lastArrival == 0 ? 0 : arrival - _lastArrival;
        var continuousSequence = _started && _hasPlayed && Distance(sequence, _expected) == 0;
        if (!_started || (interarrival >= IdleInterval &&
                          !(continuousSequence && interarrival < ContinuousGapLimit)))
            StartWindow(sequence, arrival);

        var distance = Distance(sequence, _expected);
        if (distance < 0)
        {
            if (_hasPlayed || distance <= -Capacity) return;
            _expected = sequence;
            distance = 0;
        }
        if (_packets.ContainsKey(sequence)) return;

        if (_packets.Count == Capacity)
        {
            var farthest = FindBufferedSequence(farthest: true);
            if (distance >= Distance(farthest, _expected)) return;
            _packets.Remove(farthest);
        }

        if (interarrival >= 0 && interarrival <= BurstInterval && Distance(sequence, _lastSequence) == 1)
        {
            _stablePackets = 0;
            _burstPackets = Math.Min(4, _burstPackets + 1);
            if (_burstPackets >= 3)
            {
                var burstDelay = Math.Min(MaximumPlayoutDelay,
                    PlayoutDelay + PacketInterval * (_burstPackets - 2));
                if (burstDelay > _playoutDelay)
                {
                    _playoutDelay = burstDelay;
                    if (!_hasPlayed)
                        _nextPlayout = Math.Max(_nextPlayout, arrival + _playoutDelay);
                }
            }
        }
        else
        {
            _burstPackets = 1;
            var steady = interarrival >= PacketInterval * 4 / 5 && interarrival <= PacketInterval * 6 / 5;
            _stablePackets = steady ? Math.Min(100, _stablePackets + 1) : 0;
            if (_stablePackets >= 100 && _playoutDelay > PlayoutDelay)
            {
                _playoutDelay -= PacketInterval;
                _stablePackets = 0;
            }
        }

        _packets.Add(sequence, packet);
        _lastSequence = sequence;
        _lastArrival = arrival;
    }

    public bool TryShortenSilence(ReadOnlySpan<float> decoded, long now)
    {
        // After a burst the running audio clock can retain more than the requested
        // reserve. Reclaim one silent 20 ms slot only when the next real packet is ready.
        if (!_recoveringReserve || _stablePackets < 100) return false;
        if (_packets.Count <= _playoutDelay / PacketInterval)
        {
            if (_playoutDelay == PlayoutDelay) _recoveringReserve = false;
            return false;
        }
        if (now < _nextSilenceProbe || !_packets.ContainsKey(_expected)) return false;
        _nextSilenceProbe = now + Stopwatch.Frequency / 5;
        foreach (var sample in decoded)
            if (!(Math.Abs(sample) <= 0.0001f)) return false;
        _nextPlayout -= PacketInterval;
        _nextSilenceProbe = now + Stopwatch.Frequency;
        return true;
    }

    public bool TryTake(long now, out AudioJitterItem item)
    {
        item = default;
        if (_packets.Count == 0 || now < _nextPlayout) return false;

        if (now - _nextPlayout > MaximumLag)
        {
            var newest = FindBufferedSequence(farthest: true);
            var packet = _packets[newest];
            StartWindow(newest, now);
            _packets.Add(newest, packet);
            return false;
        }

        if (_packets.Remove(_expected, out var expected))
        {
            _gapSince = null;
            _concealedPackets = 0;
            item = CreateItem(expected, null, _resetDecoder, _pendingResetGapPackets);
            _resetDecoder = false;
            _pendingResetGapPackets = 0;
        }
        else
        {
            var nextSequence = FindBufferedSequence(farthest: false);
            var distance = Distance(nextSequence, _expected);
            var packet = _packets[nextSequence];
            if (distance > 1 && ShouldWaitForReordering(now))
            {
                return false;
            }
            switch (_resetDecoder, distance)
            {
                case (false, 1):
                    // Opus FEC in this packet can recover the immediately preceding packet.
                    _gapSince = null;
                    _concealedPackets = 0;
                    item = CreateItem(null, packet, false, 0);
                    break;
                case (false, > 1) when _concealedPackets < MaximumConcealedPackets:
                    // Conceal only while a later packet proves the stream is live. Never synthesize
                    // audio indefinitely after silence or track shutdown.
                    _concealedPackets++;
                    item = CreateItem(null, null, false, 0);
                    break;
                default:
                    // Resume from the nearest packet when a reset is pending or the PLC window is exhausted.
                    _packets.Remove(nextSequence);
                    item = CreateItem(packet, null, true, Math.Max(1, distance));
                    _expected = nextSequence;
                    _resetDecoder = false;
                    _pendingResetGapPackets = 0;
                    _gapSince = null;
                    _concealedPackets = 0;
                    break;
            }
        }

        _expected = unchecked((ushort)(_expected + 1));
        // After a late wake, refill the PCM mixer with at most two ready frames.
        // Rebase the next deadline so repeated stalls do not grow the backlog.
        if (now - _nextPlayout >= PacketInterval * 2)
        {
            _nextPlayout = item.Packet is not null && _packets.ContainsKey(_expected) ? now - PacketInterval : now;
            _recoveringReserve = true;
        }
        _nextPlayout += PacketInterval;
        _hasPlayed = true;
        return true;
    }

    private bool ShouldWaitForReordering(long now)
    {
        if (_gapSince is { } gapSince) return now - gapSince < ReorderGrace;

        _gapSince = now;
        return true;
    }

    private AudioJitterItem CreateItem(byte[]? packet, byte[]? recoveryPacket, bool resetDecoder,
        int skippedPackets)
    {
        if (!_hasAudioTimestamp)
        {
            _nextAudioTimestampTicks = Stopwatch.GetElapsedTime(0).Ticks;
            _hasAudioTimestamp = true;
        }

        if (resetDecoder)
            _nextAudioTimestampTicks += AudioFrameTicks * Math.Clamp(skippedPackets, 1, Capacity);

        var timestamp = TimeSpan.FromTicks(_nextAudioTimestampTicks);
        _nextAudioTimestampTicks += AudioFrameTicks;
        return new AudioJitterItem(packet, recoveryPacket, resetDecoder, timestamp);
    }

    private void StartWindow(ushort sequence, long now)
    {
        var sequenceGap = _started ? Distance(sequence, _expected) : 0;
        var wasPlaying = _hasPlayed;
        _packets.Clear();
        _expected = sequence;
        _lastArrival = now;
        _nextPlayout = now + _playoutDelay;
        _recoveringReserve = _playoutDelay > PlayoutDelay;
        _gapSince = null;
        _concealedPackets = 0;
        _resetDecoder |= wasPlaying;
        _pendingResetGapPackets = wasPlaying ? Math.Clamp(sequenceGap, 1, Capacity) : 0;
        _hasPlayed = false;
        _started = true;
    }

    private static int Distance(ushort sequence, ushort expected) => unchecked((short)(sequence - expected));

    private ushort FindBufferedSequence(bool farthest)
    {
        var selected = _expected;
        var selectedDistance = farthest ? int.MinValue : int.MaxValue;
        foreach (var sequence in _packets.Keys)
        {
            var distance = Distance(sequence, _expected);
            if (farthest ? distance <= selectedDistance : distance >= selectedDistance) continue;
            selected = sequence;
            selectedDistance = distance;
        }
        return selected;
    }
}

internal readonly record struct AudioJitterItem(byte[]? Packet, byte[]? RecoveryPacket, bool ResetDecoder,
    TimeSpan Timestamp);
