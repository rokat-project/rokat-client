using System.Buffers.Binary;
using System.Diagnostics;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Contracts.Media.Network;
using Rokat.Media.Pion.Tracks;

namespace Rokat.Media.Pion.Connection;

internal sealed partial class PionConnection
{
    private readonly ScreenNetworkEstimator _network = new(25_512);
    private uint _networkEpoch;
    private int _roomBitrateCutKbps;
    private PionPublication? _networkScreenPublication;

    private void ApplyRoomBitrateCut(ReadOnlySpan<byte> payload)
    {
        if (_directRoute is not null || payload.Length != sizeof(int)) return;
        var limit = BinaryPrimitives.ReadInt32BigEndian(payload);
        if (limit is <= 0 or > 25_000) return;

        var pending = Volatile.Read(ref _roomBitrateCutKbps);
        if (pending <= 0 || limit < pending) Volatile.Write(ref _roomBitrateCutKbps, limit);
    }

    private async Task<PionStatistics> UpdateNetworkEstimateAsync(PionStatistics report, CancellationToken ct)
    {
        if (report.ScreenBandwidth is not { } transport) return report;
        if (_networkEpoch != report.NetworkEpoch)
        {
            _networkEpoch = report.NetworkEpoch;
            _network.Reset();
        }
        _local.TryGetValue(MediaTrackSource.Screen, out var publication);
        var reserve = transport.AudioReserveKbps.GetValueOrDefault();
        var requested = publication is { IsVideoRequested: true, ScreenMeasurements: { } screen }
            ? screen.Format.TargetBitrateKbps.GetValueOrDefault() : 0;
        var downstream = report.ScreenTargetKbps;
        var desired = downstream is > 0 ? Math.Min(requested, downstream.Value) : requested;
        var fresh = transport.FeedbackAgeMs is >= 0 and < 6000;
        var samples = fresh ? report.NetworkSamples : null;
        var restartedProfile = requested > 0 && !ReferenceEquals(publication, _networkScreenPublication);
        var decision = _network.Update(samples, requested > 0 && fresh ? requested + reserve : 0,
            Environment.TickCount64, restartedProfile);
        if (publication is null || (requested > 0 && decision.HasMediaAck))
            _networkScreenPublication = publication;
        var headroomLifetimeMs = transport.FeedbackAgeMs is >= 0 and < 2000 &&
                                 decision is { HasFeedback: true, Congested: false } && !_network.Warning
            ? 2000 - transport.FeedbackAgeMs.Value : 0;
        if (_directRoute is null)
        {
            // Room headroom also needs a live budget from the SFU for this publication.
            headroomLifetimeMs = downstream is > 0 && report.ScreenTargetAgeMs is >= 0 and < 6000
                ? Math.Min(headroomLifetimeMs, 6000 - report.ScreenTargetAgeMs.Value) : 0;
        }

        var headroomUntil = headroomLifetimeMs > 0
            ? Stopwatch.GetTimestamp() + (long)(headroomLifetimeMs * Stopwatch.Frequency / 1000) : 0;
        var budget = new byte[17];
        BinaryPrimitives.WriteUInt32BigEndian(budget, report.NetworkEpoch);
        BinaryPrimitives.WriteInt32BigEndian(budget.AsSpan(4), decision.CapacityKbps * 1000);
        BinaryPrimitives.WriteInt32BigEndian(budget.AsSpan(8), decision.ProbeKbps * 1000);
        BinaryPrimitives.WriteInt32BigEndian(budget.AsSpan(12), decision.ProbeId);
        budget[16] = fresh && decision.HasFeedback && (decision.Congested || _network.Warning) ? (byte)1 : (byte)0;
        await bridge.SendAsync(34, budget, ct).ConfigureAwait(false);

        int? uplink = desired > 0 && fresh && decision.HasFeedback
            ? Math.Max(300, decision.CapacityKbps - reserve)
            : null;
        return report with
        {
            ScreenTargetKbps = uplink is { } capacity ? Math.Min(desired, capacity) : desired > 0 ? downstream : null,
            ScreenTargetAgeMs = uplink.HasValue && (downstream is null || uplink < downstream)
                ? transport.FeedbackAgeMs
                : report.ScreenTargetAgeMs,
            ScreenKeyframeHeadroomUntil = headroomUntil,
            ScreenBandwidth = transport with
            {
                TargetKbps = decision.HasFeedback && fresh ? decision.CapacityKbps : null,
                State = decision.HasFeedback && fresh ? decision.Congested ? "congested" : _network.Warning ? "warning" : "clear" : null,
                ProbeKbps = decision.ProbeKbps,
                DecisionReason = _network.Reason,
                LossPercent = _network.LossPercent,
                QueueGrowthMs = _network.QueueGrowthMs
            }
        };
    }
}
