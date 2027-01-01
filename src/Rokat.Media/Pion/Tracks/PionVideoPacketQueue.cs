using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Pion.Transport;

namespace Rokat.Media.Pion.Tracks;

/// <summary>Buffers encoded video samples and reports gaps before they reach the decoder.</summary>
internal sealed class PionVideoPacketQueue
{
    public const int ScreenCapacityFrames = 12;
    public const int CameraCapacityFrames = 5;
    public const int DefaultCapacityBytes = 24 * 1024 * 1024;
    public static readonly TimeSpan DefaultMaximumAge = TimeSpan.FromMilliseconds(300);

    private readonly int _capacityBytes;
    private readonly TimeSpan _maximumAge;
    private readonly bool _recoverOnGap;
    private readonly PionScreenMeasurements? _measurements;
    private readonly Lock _sync = new();
    private readonly Queue<QueuedPacket> _packets;
    private readonly Channel<bool> _available = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private int _queuedBytes;
    private long _nextOrdinal, _expectedOrdinal, _dropped;
    private bool _closed;

    public int CapacityFrames { get; }

    public PionVideoPacketQueue(int capacityFrames, int capacityBytes, TimeSpan maximumAge,
        bool recoverOnGap = false, PionScreenMeasurements? measurements = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityFrames, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumAge, TimeSpan.Zero);
        CapacityFrames = capacityFrames;
        _capacityBytes = capacityBytes;
        _maximumAge = maximumAge;
        _recoverOnGap = recoverOnGap;
        _measurements = measurements;
        _packets = new Queue<QueuedPacket>(capacityFrames);
    }

    public long Dropped => Interlocked.Read(ref _dropped);
    // Only the consumer updates this value, exactly where a gap enters its decode sequence.
    public long DeliveredGaps { get; private set; }

    public int Count
    {
        get
        {
            lock (_sync) return _packets.Count;
        }
    }

    /// <summary>Takes ownership even if the queue has closed or the packet cannot fit.</summary>
    public bool Enqueue(PionMessage packet)
    {
        lock (_sync)
        {
            if (_closed)
            {
                packet.Dispose();
                return false;
            }
            var ordinal = _nextOrdinal++;
            var length = packet.Data.Length;
            if (length > _capacityBytes)
            {
                packet.Dispose();
                Interlocked.Increment(ref _dropped);
                return true;
            }

            while (_packets.Count >= CapacityFrames || length > _capacityBytes - _queuedBytes)
                DropOldestLocked();

            var notify = _packets.Count == 0;
            _packets.Enqueue(new QueuedPacket(packet, Stopwatch.GetTimestamp(), ordinal));
            _queuedBytes += length;
            if (notify) _available.Writer.TryWrite(true);
            return true;
        }
    }

    /// <summary>The current packet is borrowed until the next MoveNextAsync or disposal of this reader.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await _available.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            _available.Reader.TryRead(out _);
            while (TryDequeue(out var packet))
            {
                using (packet)
                    yield return packet.Data;
            }
        }
    }

    public void Complete()
    {
        lock (_sync)
        {
            _closed = true;
            while (_packets.TryDequeue(out var pending)) pending.Message.Dispose();
            _queuedBytes = 0;
            _available.Writer.TryComplete();
        }
    }

    private bool TryDequeue([NotNullWhen(true)] out PionMessage? packet)
    {
        lock (_sync)
        {
            while (_packets.TryPeek(out var oldest) &&
                   Stopwatch.GetElapsedTime(oldest.EnqueuedAt) > _maximumAge)
                DropOldestLocked();

            // Select and dequeue under the same lock. Merely checking for a future
            // keyframe could suppress a request even if it expired before delivery.
            if (_recoverOnGap && _packets.TryPeek(out var first) && first.Ordinal != _expectedOrdinal)
            {
                var skip = CountBeforeKeyframeLocked();
                for (var i = 0; i < skip; i++)
                {
                    var delta = _packets.Dequeue();
                    _queuedBytes -= delta.Message.Data.Length;
                    delta.Message.Dispose();
                    _measurements?.RecordDecodeRecoverySkip();
                }
            }

            if (!_packets.TryDequeue(out var queued))
            {
                packet = null;
                return false;
            }

            _queuedBytes -= queued.Message.Data.Length;
            if (queued.Ordinal != _expectedOrdinal) DeliveredGaps++;
            _expectedOrdinal = queued.Ordinal + 1;
            packet = queued.Message;
            return true;
        }
    }

    private int CountBeforeKeyframeLocked()
    {
        var count = 0;
        foreach (var queued in _packets)
        {
            var data = queued.Message.Data.Span;
            var headerLength = queued.Message.Kind == 5 ? 3 : 2;
            if (data.Length > headerLength && data[1] == 1) return count;
            count++;
        }
        // Without a usable keyframe the decoder must still see the gap and request one.
        return 0;
    }

    private void DropOldestLocked()
    {
        if (!_packets.TryDequeue(out var dropped)) return;
        _queuedBytes -= dropped.Message.Data.Length;
        dropped.Message.Dispose();
        Interlocked.Increment(ref _dropped);
    }

    private readonly record struct QueuedPacket(PionMessage Message, long EnqueuedAt, long Ordinal);
}
