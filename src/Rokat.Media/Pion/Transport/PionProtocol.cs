using System.Buffers;
using System.Text.Json.Serialization;
using Rokat.Media.Pion.Diagnostics;

namespace Rokat.Media.Pion.Transport;

/// <summary>Owns one bridge message. Only video may lease storage larger than its valid payload.</summary>
internal sealed class PionMessage(byte kind, byte[] payload) : IDisposable
{
    private ArrayPool<byte>? _pool;
    public byte Kind { get; } = kind;
    public ReadOnlyMemory<byte> Data { get; } = payload;

    // Audio and signaling retain exact arrays independently of the bridge reader.
    public byte[] Payload => Data.Length == payload.Length
        ? payload : throw new InvalidOperationException("Use the bounded video payload.");

    public PionMessage(byte kind, byte[] buffer, int length, ArrayPool<byte> pool) : this(kind, buffer)
    {
        if (kind is not (5 or 6)) throw new ArgumentOutOfRangeException(nameof(kind));
        Data = buffer.AsMemory(0, length);
        _pool = pool;
    }

    public void Dispose() => Interlocked.Exchange(ref _pool, null)?.Return(payload);
}
internal sealed record PionConnect(string Url, string Token, Guid InstanceId, string IdentityKey, string? LanServerHost);
internal sealed record PionDirectConnect(Guid PeerId, string? RemoteOffer, IReadOnlyList<PionDirectIceServer> IceServers, string? LanServerHost);
internal sealed record PionDirectRestart(string Operation, string? Description,
    IReadOnlyList<PionDirectIceServer>? IceServers);
internal sealed record PionReady(int Slot, int RoomSize, int SourceCount);
internal sealed record PionMicrophoneState(string Type, bool IsMuted);
internal sealed record PionControl(string Type, string Source, bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Slot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Identity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Width = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FramesPerSecond = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TargetBitrateKbps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SpatialLayer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Codec = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ScreenPreviewId = null);
internal sealed record PionRosterTrack(int Slot, string Identity, string Source, long Epoch,
    int? Width = null, int? Height = null, int? FramesPerSecond = null, int? TargetBitrateKbps = null,
    string? Codec = null, bool? IsMuted = null, bool ScreenPreview = false);
internal sealed record PionNotification(string Type, PionRosterTrack[]? Tracks, string? Error, string? Source,
    bool? Enabled, int? Slot, string? Action = null, string? Reason = null, uint? RtpTime = null,
    int? PublisherSlot = null, long? Epoch = null, Guid? ScreenPreviewId = null, string? Image = null);
internal sealed record PionScreenPreviewRequest(int Slot, long Epoch, string Identity)
{
    public string Type => "screen-preview-request";
}

internal sealed record PionScreenPreviewFrame(Guid ScreenPreviewId, long Epoch, byte[] Image)
{
    public string Type => "screen-preview-frame";
}

/// <summary>Provides JSON metadata for the Pion bridge's control messages and telemetry.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PionConnect))]
[JsonSerializable(typeof(PionDirectConnect))]
[JsonSerializable(typeof(PionDirectIceCandidate))]
[JsonSerializable(typeof(PionDirectRestart))]
[JsonSerializable(typeof(PionReady))]
[JsonSerializable(typeof(PionMicrophoneState))]
[JsonSerializable(typeof(PionControl))]
[JsonSerializable(typeof(PionScreenPreviewRequest))]
[JsonSerializable(typeof(PionScreenPreviewFrame))]
[JsonSerializable(typeof(PionNotification))]
[JsonSerializable(typeof(PionStatistics))]
internal sealed partial class PionJsonContext : JsonSerializerContext;
