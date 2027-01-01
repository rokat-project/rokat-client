using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Pion.Transport;

namespace Rokat.Media.Pion.Tracks;

/// <summary>Turns bounded encoded input from a single remote track into owned Rokat media frames.</summary>
internal sealed class PionSubscription : IMediaSubscription
{
    private readonly PionOpus _opus;
    private readonly PionVideoCodec _video;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _stopped;
    private readonly Channel<byte[]>? _packets;
    private readonly PionVideoPacketQueue? _videoPackets;
    private readonly Func<CancellationToken, Task>? _requestVideoKeyframe;
    private int _disposed;

    public PionSubscription(MediaRemoteTrack track, PionOpus opus, PionVideoCodec video,
        MediaVideoFormat? videoFormat, MediaVideoFormat? sourceVideoFormat,
        Func<CancellationToken, Task>? requestVideoKeyframe)
    {
        Track = track;
        _opus = opus;
        _video = video;
        VideoFormat = videoFormat;
        SourceVideoFormat = sourceVideoFormat ?? videoFormat;
        _requestVideoKeyframe = requestVideoKeyframe;
        if (track.Source == MediaTrackSource.Screen && SourceVideoFormat is { } format)
            ScreenMeasurements = new PionScreenMeasurements(format);
        _stopped = _lifetime.Token;
        if (track.Source is MediaTrackSource.Screen or MediaTrackSource.Camera)
        {
            var capacity = track.Source == MediaTrackSource.Screen
                ? PionVideoPacketQueue.ScreenCapacityFrames
                : PionVideoPacketQueue.CameraCapacityFrames;
            _videoPackets = new PionVideoPacketQueue(capacity, PionVideoPacketQueue.DefaultCapacityBytes,
                PionVideoPacketQueue.DefaultMaximumAge, requestVideoKeyframe is not null, ScreenMeasurements);
            return;
        }
        _packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(PionAudioJitterBuffer.Capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    }

    public MediaRemoteTrack Track { get; }
    public MediaVideoFormat? VideoFormat { get; }
    public MediaVideoFormat? SourceVideoFormat { get; }
    public PionScreenMeasurements? ScreenMeasurements { get; }

    public void Enqueue(PionMessage message)
    {
        if (_videoPackets is not null)
        {
            var payload = message.Data;
            if (Track.Source == MediaTrackSource.Screen)
            {
                var expectedCodec = SourceVideoFormat?.Codec == MediaVideoCodec.H264 ? 2 : 1;
                if (payload.Length <= 3 || payload.Span[2] != expectedCodec)
                {
                    message.Dispose();
                    return;
                }
                if (_videoPackets.Enqueue(message)) ScreenMeasurements?.RecordEncodedFrame(payload.Length - 3);
            }
            else _videoPackets.Enqueue(message);
            return;
        }

        _packets!.Writer.TryWrite(message.Payload);
    }

    public MediaQueueDiagnostics? GetDecodeQueueDiagnostics()
    {
        if (_videoPackets is null) return null;
        var dropped = _videoPackets.Dropped;
        return new MediaQueueDiagnostics("video.decode", Track.TrackId, null, null,
            _videoPackets.Count, _videoPackets.CapacityFrames, dropped, dropped);
    }

    public async IAsyncEnumerable<AudioFrame> ReadAudioAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Track.Kind != MediaTrackKind.Audio || _packets is null) yield break;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopped, cancellationToken);
        var channels = Track.Source == MediaTrackSource.ScreenAudio ? 2 : 1;
        var decoder = _opus.CreateDecoder(channels);
        try
        {
            var jitter = new PionAudioJitterBuffer();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            Task<bool>? readable = null;
            var tick = timer.WaitForNextTickAsync(linked.Token).AsTask();
            while (true)
            {
                readable ??= _packets.Reader.WaitToReadAsync(linked.Token).AsTask();
                if (jitter.HasPackets) await Task.WhenAny(readable, tick).ConfigureAwait(false);
                else await readable.ConfigureAwait(false);
                if (readable.IsCompleted)
                {
                    if (!await readable.ConfigureAwait(false)) break;
                    while (_packets.Reader.TryRead(out var packet))
                    {
                        if (packet.Length <= 3) continue;
                        var sequence = (ushort)((packet[1] << 8) | packet[2]);
                        jitter.Add(sequence, packet, Stopwatch.GetTimestamp());
                    }

                    readable = null;
                }

                if (tick.IsCompleted)
                {
                    if (!await tick.ConfigureAwait(false)) break;
                    tick = timer.WaitForNextTickAsync(linked.Token).AsTask();
                }

                long now;
                while (jitter.TryTake(now = Stopwatch.GetTimestamp(), out var item))
                {
                    if (item.ResetDecoder) _opus.ResetDecoder(decoder);
                    var timestamp = item.Timestamp;
                    AudioFrame? frame;
                    if (item.Packet is not null)
                        frame = _opus.Decode(decoder, item.Packet.AsSpan(3), channels, timestamp);
                    else if (item.RecoveryPacket is not null)
                    {
                        frame = _opus.Decode(decoder, item.RecoveryPacket.AsSpan(3), channels, timestamp, fec: true);
                        frame ??= _opus.Decode(decoder, ReadOnlySpan<byte>.Empty, channels, timestamp,
                            concealLoss: true);
                    }
                    else
                        frame = _opus.Decode(decoder, ReadOnlySpan<byte>.Empty, channels, timestamp, concealLoss: true);

                    if (frame is null) continue;
                    if (item.Packet is not null && jitter.TryShortenSilence(frame.Samples.Span, now))
                    {
                        frame.Dispose();
                        continue;
                    }
                    yield return frame;
                }
            }
        }
        finally
        {
            // A consumer failure can dispose this iterator with a packet wait still pending.
            // Retire that wait before another decoder takes over the single-reader channel.
            linked.Cancel();
            _opus.DestroyDecoder(decoder);
        }
    }

    public async IAsyncEnumerable<VideoFrame> ReadVideoAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Track.Kind != MediaTrackKind.Video) yield break;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopped, cancellationToken);
        var videoPackets = _videoPackets!;
        var output = VideoFormat!;
        var recovery = _requestVideoKeyframe is not null
            ? new PionVideoDecodeRecovery(() => videoPackets.DeliveredGaps, _requestVideoKeyframe)
            : null;
        await foreach (var frame in _video.DecodeAsync(videoPackets.ReadAllAsync(linked.Token),
                           SourceVideoFormat!, output,
                           Track.Source == MediaTrackSource.Screen, ScreenMeasurements, recovery, linked.Token)
                           .ConfigureAwait(false))
            yield return frame;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _videoPackets?.Complete();
        _packets?.Writer.TryComplete();
        _lifetime.Cancel();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
