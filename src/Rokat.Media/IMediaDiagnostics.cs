using Rokat.Media.Audio;

namespace Rokat.Media;

public sealed record MediaTransportDiagnostics(
    DateTimeOffset CapturedAt,
    ulong? BytesSent,
    ulong? BytesReceived,
    long? PacketsLost,
    long? FramesDecoded,
    long? FramesDropped,
    double? RoundTripMilliseconds,
    IReadOnlyList<string> Codecs,
    IReadOnlyList<string> CandidateTypes,
    IReadOnlyList<string> TransportProtocols,
    IReadOnlyList<MediaSelectedIceCandidatePairDiagnostics> SelectedIcePairs,
    IReadOnlyList<MediaIceTransportDiagnostics> IceTransports,
    IReadOnlyList<MediaVideoPublicationDiagnostics> VideoPublications,
    ulong? RtpPacketsReceived = null,
    IReadOnlyList<MediaRtpReceptionDiagnostics>? RtpReceptions = null,
    IReadOnlyList<MediaVideoStreamDiagnostics>? VideoStreams = null,
    IReadOnlyList<MediaParticipantConnectionQuality>? ConnectionQualities = null,
    IReadOnlyList<MediaQueueDiagnostics>? Queues = null,
    AudioPipelineDiagnostics? Audio = null,
    IReadOnlyList<MediaScreenFrameDiagnostics>? ScreenFrames = null,
    MediaScreenBandwidthDiagnostics? ScreenBandwidth = null);

public sealed record MediaScreenBandwidthDiagnostics(
    double? FeedbackAgeMs, int? TargetKbps, string? State, int? ProbeKbps,
    int? ScreenCapKbps = null, int? AudioRateKbps = null, int? AudioReserveKbps = null,
    string? DecisionReason = null, int? LossPercent = null, int? QueueGrowthMs = null);

public sealed record MediaScreenFrameDiagnostics(
    ulong Serial,
    bool Outbound,
    uint RtpTime,
    bool Keyframe,
    int Bytes,
    long OccurredUs,
    long EncodeUs,
    long QueueUs,
    long PacketSpanUs,
    int Packets,
    bool Dropped,
    long AssemblyUs,
    int PreviousDrops,
    string? DropReason = null,
    long? FirstPacketUs = null,
    long? LastPacketUs = null,
    uint? CaptureRtpTime = null);

public sealed record MediaRtpReceptionDiagnostics(
    string StreamId,
    ulong PacketsReceived,
    long PacketsLost,
    double? JitterMilliseconds = null,
    string? Kind = null,
    long? TimestampMicroseconds = null,
    uint? Ssrc = null,
    ulong? ConcealedSamples = null,
    ulong? SilentConcealedSamples = null,
    double? JitterBufferDelaySeconds = null,
    ulong? JitterBufferEmittedCount = null,
    ulong? InsertedSamplesForDeceleration = null,
    ulong? RemovedSamplesForAcceleration = null,
    MediaTrackSource? Source = null);

public sealed record MediaSelectedIceCandidatePairDiagnostics(
    string Direction,
    string State,
    bool Nominated,
    string? LocalCandidateType,
    string? RemoteCandidateType,
    string? Protocol,
    double? RoundTripMilliseconds,
    string TransportId,
    string PairId,
    string? LocalAddress,
    int? LocalPort,
    string? RemoteAddress,
    int? RemotePort,
    ulong PacketsSent,
    ulong PacketsReceived,
    ulong BytesSent,
    ulong BytesReceived);

public sealed record MediaIceTransportDiagnostics(
    string Direction,
    string TransportId,
    string SelectedCandidatePairId,
    string IceState,
    string DtlsState,
    ulong PacketsSent,
    ulong PacketsReceived,
    ulong BytesSent,
    ulong BytesReceived,
    long? TimestampMicroseconds = null);

public sealed record MediaVideoPublicationDiagnostics(
    string TrackName,
    MediaTrackSource? Source,
    uint Width,
    uint Height,
    string MimeType,
    bool Simulcast,
    MediaVideoCodec? SelectedCodec = null,
    string? ScalabilityMode = null,
    int? RequestedFramesPerSecond = null,
    int? MaximumBitrateKbps = null);

public sealed record MediaVideoStreamDiagnostics(
    string StreamId,
    string Direction,
    string? TrackIdentifier,
    string? Codec,
    uint? Width,
    uint? Height,
    double? FramesPerSecond,
    double? BitrateKbps,
    string? ScalabilityMode,
    string? Rid,
    bool? Active,
    string? QualityLimitationReason,
    string? CodecImplementation,
    double? AverageProcessingMilliseconds,
    double? ReceivedFramesPerSecond = null,
    double? PacketLossPercentage = null,
    MediaScreenEncoderDiagnostics? ScreenEncoder = null,
    long? DecodeRecoverySkips = null);

public sealed record MediaScreenEncoderDiagnostics(
    int? ConfiguredFps, int? ConfiguredKbps, bool Requested, int? TargetFps, int? TargetKbps,
    long ManagedEncoderCreates, long RateUpdates, long CadenceSkips, long StaticSkips, long EncoderSkips,
    int? MotionReferenceKbps, MediaScreenBridgeDiagnostics? Bridge = null);

public sealed record MediaScreenBridgeDiagnostics(
    int SampleWindowCount,
    long ManagedWriteCount,
    double? ManagedWriteAverageMilliseconds,
    double? ManagedWriteMaximumMilliseconds,
    long DequeuedAckCount,
    double? DequeuedAckAverageMilliseconds,
    double? DequeuedAckMaximumMilliseconds);

public sealed record MediaQueueDiagnostics(
    string Name,
    string? TrackId,
    double? DepthMilliseconds,
    double? CapacityMilliseconds,
    int? DepthFrames = null,
    int? CapacityFrames = null,
    long? OverflowCount = null,
    long? DroppedFrames = null,
    long? UnderrunCount = null,
    double? OldestFrameAgeMilliseconds = null,
    long? DroppedSamples = null,
    double? ConsumerWaitMilliseconds = null,
    double? MaximumConsumerWaitMilliseconds = null,
    long? OverBudgetCount = null,
    long? ProducedFrames = null,
    long? RejectedFrames = null);

public enum MediaConnectionQuality
{
    Unknown,
    Poor,
    Good,
    Excellent,
    Lost
}

public sealed record MediaParticipantConnectionQuality(
    string ParticipantIdentity,
    MediaConnectionQuality Quality,
    DateTimeOffset ObservedAt);

/// <summary>Provides bounded local queue counters; unavailable native measurements remain null.</summary>
public interface IMediaQueueDiagnostics
{
    IReadOnlyList<MediaQueueDiagnostics> GetQueueDiagnostics();
}

/// <summary>Reads native RTC counters and the currently selected ICE transport without credentials or room tokens.</summary>
public interface IMediaDiagnostics
{
    Task<MediaTransportDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken = default);
}
