using System.Text.Json.Serialization;
using Rokat.Contracts.Media.Network;

namespace Rokat.Media.Pion.Diagnostics;

internal sealed record PionStatistics(string IceState, string DtlsState, PionPairStatistics? Pair,
    PionRtpStatistics[] Streams, ulong Dropped, double? VideoLoss, double? ScreenLoss,
    MediaScreenFrameDiagnostics[]? ScreenFrames, int? ScreenTargetKbps,
    MediaScreenBandwidthDiagnostics? ScreenBandwidth = null, uint NetworkEpoch = 0, TransportFeedbackSample[]? NetworkSamples = null,
    double? ScreenTargetAgeMs = null)
{
    [JsonIgnore]
    public long ScreenKeyframeHeadroomUntil { get; init; }
}
internal sealed record PionPairStatistics(string State, bool Nominated, string Local, string Remote, string Protocol,
    string? RelayProtocol, double? Rtt, ulong PacketsSent, ulong PacketsReceived, ulong BytesSent, ulong BytesReceived,
    ulong Generation = 0);
internal sealed record PionRtpStatistics(string Track, uint Ssrc, ulong Packets, long Lost, double Jitter);

/// <summary>Projects the selected ICE route and inbound RTP metrics into Rokat's media diagnostics.</summary>
internal sealed class PionTelemetry(Action<MediaParticipantConnectionQuality>? qualityChanged = null)
{
    private const string TransportId = "pion";
    private const int ScreenFrameWindow = 512;
    private static readonly string[] DefaultCodecs = ["audio/opus", "video/AV1"];
    private readonly Queue<MediaScreenFrameDiagnostics> _screenFrames = new();
    private ulong _lastScreenFrameSerial;
    private Dictionary<string, PionRtpStatistics> _previousStreams = new(StringComparer.Ordinal);
    private Dictionary<string, MediaParticipantConnectionQuality> _qualities = new(StringComparer.Ordinal);
    private MediaTransportDiagnostics _latest = Empty();
    private int _videoDivisor = 1;
    private int _steadyVideoSamples;

    public MediaTransportDiagnostics Latest => Volatile.Read(ref _latest);
    public int VideoDivisor => Volatile.Read(ref _videoDivisor);

    internal static MediaTransportDiagnostics Empty() =>
        new(DateTimeOffset.UtcNow, null, null, null, null, null, null, [], [], [], [], [], []);

    public void Update(PionStatistics statistics, IReadOnlyDictionary<string, MediaRemoteTrack> tracks,
        bool adaptVideoRate = true, IReadOnlyList<MediaVideoStreamDiagnostics>? video = null,
        long? framesDecoded = null, MediaQueueDiagnostics? decodeQueue = null)
    {
        if (adaptVideoRate) UpdateVideoRate(statistics.VideoLoss);
        if (statistics.ScreenFrames is { } screenFrames)
        {
            foreach (var screenFrame in screenFrames)
            {
                if (screenFrame.Serial <= _lastScreenFrameSerial) continue;
                _lastScreenFrameSerial = screenFrame.Serial;
                if (_screenFrames.Count == ScreenFrameWindow) _screenFrames.Dequeue();
                _screenFrames.Enqueue(screenFrame);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var inbound = new List<MediaRtpReceptionDiagnostics>();
        var streams = new Dictionary<string, PionRtpStatistics>(StringComparer.Ordinal);
        var quality = new Dictionary<string, MediaParticipantConnectionQuality>(StringComparer.Ordinal);
        foreach (var stream in statistics.Streams)
        {
            if (!tracks.TryGetValue(stream.Track, out var track)) continue;
            inbound.Add(new MediaRtpReceptionDiagnostics(track.TrackId, stream.Packets, stream.Lost, stream.Jitter,
                track.Kind == MediaTrackKind.Audio ? "audio" : "video", Ssrc: stream.Ssrc, Source: track.Source));
            streams[track.TrackId] = stream;
            if (!_previousStreams.TryGetValue(track.TrackId, out var prior) || stream.Ssrc != prior.Ssrc ||
                stream.Packets < prior.Packets)
                continue;

            var received = stream.Packets - prior.Packets;
            var lost = Math.Max(0, stream.Lost - prior.Lost);
            if (received == 0 && lost == 0) continue;
            var loss = lost / ((double)received + lost);
            var level = loss >= 0.10 || stream.Jitter >= 80
                ? MediaConnectionQuality.Poor
                : loss >= 0.02 || stream.Jitter >= 25 ? MediaConnectionQuality.Good : MediaConnectionQuality.Excellent;
            if (!quality.TryGetValue(track.ParticipantIdentity, out var current) || level < current.Quality)
                quality[track.ParticipantIdentity] = new MediaParticipantConnectionQuality(track.ParticipantIdentity, level, now);
        }

        // Keep the last sample while the subscribed sender is silent. Discard it when the track disappears.
        foreach (var (identity, previous) in _qualities)
            if (tracks.Values.Any(track => track.ParticipantIdentity == identity))
                quality.TryAdd(identity, previous);

        var pair = statistics.Pair;
        var pairId = pair switch
        {
            null => string.Empty,
            _ => FormattableString.Invariant($"pion-selected-{pair.Generation}")
        };
        MediaSelectedIceCandidatePairDiagnostics[] pairs = pair is null ? [] :
        [
            new MediaSelectedIceCandidatePairDiagnostics("bundled", pair.State, pair.Nominated, pair.Local, pair.Remote, pair.Protocol, pair.Rtt,
                TransportId, pairId, null, null, null, null, pair.PacketsSent, pair.PacketsReceived,
                pair.BytesSent, pair.BytesReceived)
        ];
        MediaIceTransportDiagnostics[] transports =
        [
            new("bundled", TransportId, pairId, statistics.IceState,
                statistics.DtlsState, pair?.PacketsSent ?? 0, pair?.PacketsReceived ?? 0, pair?.BytesSent ?? 0,
                pair?.BytesReceived ?? 0)
        ];
        string[] protocols = pair is null ? [] : string.IsNullOrEmpty(pair.RelayProtocol)
            ? [pair.Protocol]
            : [pair.Protocol, pair.RelayProtocol];
        var bridgeQueue = new MediaQueueDiagnostics("pion-native-receive", null, null, null,
            CapacityFrames: 128, DroppedFrames: (long)Math.Min(statistics.Dropped, long.MaxValue));
        var codecs = DefaultCodecs.Concat((video ?? []).Select(stream => stream.Codec).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var snapshot = new MediaTransportDiagnostics(now, pair?.BytesSent, pair?.BytesReceived,
            inbound.Sum(stream => stream.PacketsLost), framesDecoded, decodeQueue?.DroppedFrames, pair?.Rtt,
            codecs,
            pair is null ? [] : [pair.Local, pair.Remote], (string[])[.. protocols.Distinct(StringComparer.Ordinal)],
            pairs, transports, [],
            RtpPacketsReceived: inbound.Aggregate(0UL, (total, stream) => total + stream.PacketsReceived),
            RtpReceptions: inbound, VideoStreams: video, ConnectionQualities: (MediaParticipantConnectionQuality[])[.. quality.Values],
            Queues: decodeQueue is null ? [bridgeQueue] : [bridgeQueue, decodeQueue],
            ScreenFrames: _screenFrames.Count == 0 ? null : _screenFrames.ToArray(),
            ScreenBandwidth: statistics.ScreenBandwidth is { } bandwidth
                ? bandwidth with { ScreenCapKbps = statistics.ScreenTargetKbps } : null);
        Volatile.Write(ref _latest, snapshot);

        if (qualityChanged is not null)
        {
            foreach (var (identity, sample) in quality)
                if (!_qualities.TryGetValue(identity, out var previous) || previous.Quality != sample.Quality)
                    qualityChanged(sample);
            foreach (var identity in _qualities.Keys.Where(identity => !quality.ContainsKey(identity)))
                qualityChanged(new MediaParticipantConnectionQuality(identity, MediaConnectionQuality.Unknown, now));
            _qualities = quality;
        }
        _previousStreams = streams;
    }

    private void UpdateVideoRate(double? loss)
    {
        if (loss is null) return;
        var target = loss >= 12 ? 4 : loss >= 5 ? 2 : 1;
        var current = VideoDivisor;
        if (target > current)
        {
            Volatile.Write(ref _videoDivisor, target);
            _steadyVideoSamples = 0;
        }
        else if (target < current && ++_steadyVideoSamples >= 5)
        {
            Volatile.Write(ref _videoDivisor, Math.Max(target, current / 2));
            _steadyVideoSamples = 0;
        }
        else if (target == current) _steadyVideoSamples = 0;
    }
}
