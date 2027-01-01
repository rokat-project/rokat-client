using Rokat.Media;
using Rokat.Media.Audio;
using Rokat.Media.Diagnostics;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Projects RTC measurements onto fields that contain no identities, addresses or track labels.</summary>
internal sealed record ClientMediaDiagnosticSample(
    DateTimeOffset TimeUtc, bool IsDirectCall, bool CameraPublishing, bool ScreenPublishing, bool ScreenAudioPublishing,
    ulong? BytesSent, ulong? BytesReceived, long? PacketsLost, ulong? RtpPacketsReceived, long? FramesDecoded,
    long? FramesDropped, double? RoundTripMilliseconds, string[] Codecs, string[] CandidateTypes, string[] Protocols,
    DiagnosticIcePair[] IcePairs, DiagnosticIceTransport[] Transports, DiagnosticRtp[] Reception,
    DiagnosticVideo[] Video, DiagnosticPublication[] Publications, DiagnosticQueue[] Queues,
    AudioPipelineDiagnostics? Audio, MediaScreenBandwidthDiagnostics? ScreenBandwidth,
    DiagnosticScreenFrameWindow[]? ScreenFrameWindows)
{
    private const int StreamLimit = 12;

    public static ClientMediaDiagnosticSample Create(MediaTransportDiagnostics value, bool camera, bool screen,
        bool screenAudio, bool isDirectCall, DiagnosticScreenFrameWindow[]? screenFrameWindows) => new(
        value.CapturedAt.ToUniversalTime(), isDirectCall, camera, screen, screenAudio, value.BytesSent,
        value.BytesReceived, value.PacketsLost, value.RtpPacketsReceived, value.FramesDecoded, value.FramesDropped,
        value.RoundTripMilliseconds, KnownValues(value.Codecs, Codec), KnownValues(value.CandidateTypes, Candidate),
        KnownValues(value.TransportProtocols, Protocol),
        [.. value.SelectedIcePairs.Take(StreamLimit).Select(pair => new DiagnosticIcePair(Direction(pair.Direction),
            Candidate(pair.LocalCandidateType), Candidate(pair.RemoteCandidateType), Protocol(pair.Protocol),
            pair.RoundTripMilliseconds, pair.Nominated, pair.PacketsSent, pair.PacketsReceived))],
        [.. value.IceTransports.Take(StreamLimit).Select(transport => new DiagnosticIceTransport(
            Direction(transport.Direction), IceState(transport.IceState), DtlsState(transport.DtlsState),
            transport.PacketsSent, transport.PacketsReceived, transport.BytesSent, transport.BytesReceived))],
        [.. (value.RtpReceptions ?? []).Take(StreamLimit).Select(stream => new DiagnosticRtp(
            stream.Kind is "audio" or "video" ? stream.Kind : null, stream.PacketsReceived, stream.PacketsLost,
            stream.JitterMilliseconds, stream.ConcealedSamples, stream.JitterBufferDelaySeconds,
            stream.JitterBufferEmittedCount, stream.Source))],
        [.. (value.VideoStreams ?? []).Take(StreamLimit).Select(stream => new DiagnosticVideo(
            Direction(stream.Direction), Codec(stream.Codec), stream.Width, stream.Height, stream.FramesPerSecond,
            stream.BitrateKbps, ScalabilityMode(stream.ScalabilityMode), stream.Active, stream.QualityLimitationReason is
                "LimitationNone" or "LimitationCpu" or "LimitationBandwidth" or "LimitationOther"
                    ? stream.QualityLimitationReason : null,
            stream.AverageProcessingMilliseconds, stream.ReceivedFramesPerSecond, stream.PacketLossPercentage,
            ScreenKeyframeDiagnostics.IsAllowedBackend(stream.CodecImplementation) ||
                stream.CodecImplementation is "libdav1d" or "h264"
                ? stream.CodecImplementation : null, stream.ScreenEncoder, stream.DecodeRecoverySkips))],
        [.. value.VideoPublications.Take(StreamLimit).Select(track => new DiagnosticPublication(track.Source,
            Codec(track.MimeType), track.Width, track.Height, track.Simulcast, track.SelectedCodec,
            ScalabilityMode(track.ScalabilityMode), track.RequestedFramesPerSecond, track.MaximumBitrateKbps))],
        [.. (value.Queues ?? []).Take(StreamLimit).Select(queue => new DiagnosticQueue(
            queue.Name is "video.publication" or "video.capture" or "audio-playback" or "video.presentation" or
                "video.decode" or "video.render" or "audio-publication" or "pion-native-receive" ? queue.Name : null,
            queue.DepthMilliseconds, queue.CapacityMilliseconds, queue.DepthFrames, queue.CapacityFrames,
            queue.OverflowCount, queue.DroppedFrames, queue.UnderrunCount, queue.OldestFrameAgeMilliseconds,
            queue.DroppedSamples, queue.ConsumerWaitMilliseconds, queue.MaximumConsumerWaitMilliseconds,
            queue.OverBudgetCount, queue.ProducedFrames, queue.RejectedFrames, queue.TrackId switch
            {
                "local-screen" => MediaTrackSource.Screen,
                "local-camera" => MediaTrackSource.Camera,
                _ => null
            }))], value.Audio, value.ScreenBandwidth, screenFrameWindows);

    private static string[] KnownValues(IEnumerable<string> values, Func<string?, string?> filter) =>
        [.. values.Select(filter).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static string? Codec(string? value) => value?.ToLowerInvariant() switch
    {
        "audio/opus" => "audio/opus",
        "audio/pcmu" => "audio/pcmu",
        "audio/pcma" => "audio/pcma",
        "audio/g722" => "audio/g722",
        "audio/red" => "audio/red",
        "video/av1" => "video/av1",
        "video/vp8" => "video/vp8",
        "video/vp9" => "video/vp9",
        "video/h264" => "video/h264",
        "video/rtx" => "video/rtx",
        _ => null
    };

    private static string? Candidate(string? value) => value is "host" or "srflx" or "prflx" or "relay" or
        "Host" or "Srflx" or "Prflx" or "Relay" or
        "CandidateHost" or "CandidateSrflx" or "CandidatePrflx" or "CandidateRelay" or
        "IceCandidateHost" or "IceCandidateSrflx" or "IceCandidatePrflx" or "IceCandidateRelay" ? value : null;

    private static string? Direction(string? value) =>
        value is "publisher" or "subscriber" or "inbound" or "outbound" or "bundled" ? value : null;

    private static string? Protocol(string? value) => value is "udp" or "tcp" or "tls" ? value : null;

    private static string? ScalabilityMode(string? value)
    {
        if (value is null || value.Length < 4 || value[0] is not ('L' or 'S') ||
            value[1] is < '1' or > '3' || value[2] != 'T' || value[3] is < '1' or > '3') return null;
        return value.AsSpan(4) is "" or "h" or "_KEY" or "_KEY_SHIFT" ? value : null;
    }

    private static string? IceState(string value) => value is
        "IceTransportNew" or "IceTransportChecking" or "IceTransportConnected" or "IceTransportCompleted" or
        "IceTransportFailed" or "IceTransportDisconnected" or "IceTransportClosed" or
        "new" or "checking" or "connected" or "completed" or "failed" or "disconnected" or "closed"
            ? value : null;

    private static string? DtlsState(string value) => value is
        "DtlsTransportNew" or "DtlsTransportConnecting" or "DtlsTransportConnected" or "DtlsTransportClosed" or
        "DtlsTransportFailed" or "new" or "connecting" or "connected" or "closed" or "failed" ? value : null;
}

internal sealed record DiagnosticIcePair(string? Direction, string? LocalType, string? RemoteType, string? Protocol,
    double? RoundTripMilliseconds, bool Nominated, ulong PacketsSent, ulong PacketsReceived);

internal sealed record DiagnosticIceTransport(string? Direction, string? IceState, string? DtlsState,
    ulong PacketsSent, ulong PacketsReceived, ulong BytesSent, ulong BytesReceived);

internal sealed record DiagnosticRtp(string? Kind, ulong PacketsReceived, long PacketsLost, double? JitterMilliseconds,
    ulong? ConcealedSamples, double? JitterBufferDelaySeconds, ulong? JitterBufferEmittedCount, MediaTrackSource? Source);

internal sealed record DiagnosticVideo(string? Direction, string? Codec, uint? Width, uint? Height,
    double? FramesPerSecond, double? BitrateKbps, string? ScalabilityMode, bool? Active, string? QualityLimitationReason,
    double? AverageProcessingMilliseconds, double? ReceivedFramesPerSecond, double? PacketLossPercentage,
    string? CodecImplementation, MediaScreenEncoderDiagnostics? ScreenEncoder, long? DecodeRecoverySkips);

internal sealed record DiagnosticPublication(MediaTrackSource? Source, string? MimeType, uint Width, uint Height,
    bool Simulcast, MediaVideoCodec? SelectedCodec, string? ScalabilityMode, int? RequestedFramesPerSecond,
    int? MaximumBitrateKbps);

internal sealed record DiagnosticQueue(string? Name, double? DepthMilliseconds, double? CapacityMilliseconds,
    int? DepthFrames, int? CapacityFrames, long? OverflowCount, long? DroppedFrames, long? UnderrunCount,
    double? OldestFrameAgeMilliseconds, long? DroppedSamples, double? ConsumerWaitMilliseconds,
    double? MaximumConsumerWaitMilliseconds, long? OverBudgetCount, long? ProducedFrames, long? RejectedFrames,
    MediaTrackSource? Source);

internal readonly record struct DiagnosticMediaState(DateTimeOffset TimeUtc, MediaConnectionState State,
    MediaDisconnectReason? DisconnectReason);
