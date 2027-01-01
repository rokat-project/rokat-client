using System.Diagnostics;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Diagnostics;

namespace Rokat.Media.Pion.Connection;

internal sealed partial class PionConnection
{
    private int _screenTargetKbps;

    private void UpdateDiagnostics(PionStatistics report)
    {
        var cap = report.ScreenTargetKbps.GetValueOrDefault();
        var routes = Volatile.Read(ref _routes);
        var room = _directRoute is null;
        var tracks = routes.ToDictionary(route =>
        {
            var source = route.Track.Source == MediaTrackSource.Screen
                ? route.VideoFormat?.Codec == MediaVideoCodec.H264 ? "screen-h264" : "screen-av1"
                : room && route.Track.Source == MediaTrackSource.Microphone ? "opus" : route.Source;
            return room ? $"{source}-{route.Slot}" : source;
        }, route => route.Track, StringComparer.Ordinal);
        _local.TryGetValue(MediaTrackSource.Screen, out var publication);
        var subscriptions = Volatile.Read(ref _subscriptions);
        var subscription = subscriptions.FirstOrDefault(s => s?.Track.Source == MediaTrackSource.Screen);

        var videoStreams = new List<MediaVideoStreamDiagnostics>(2);
        var now = Stopwatch.GetTimestamp();
        if (publication?.ScreenMeasurements is { } outgoing)
        {
            var sample = outgoing.TakeSample(now);
            outgoing.ObserveReceiverCap(sample, _screenTargetKbps, cap, now, room);
            if (!room)
            {
                var bandwidth = report.ScreenBandwidth;
                var frames = report.ScreenFrames;
                var sent = 0;
                var late = 0;
                var queueDrops = false;
                foreach (var frame in frames ?? [])
                {
                    if (!frame.Outbound) continue;
                    if (frame.Dropped) queueDrops |= frame.DropReason is "queueOverflow" or "queueExpired";
                    else
                    {
                        sent++;
                        if (frame.QueueUs >= 80_000) late++;
                    }
                }
                var videoSent = sent > 0;
                // A single paced IDR may wait while the rest of the stream is on time.
                var queueLate = queueDrops || late >= 3 && late * 4 >= sent;
                var age = bandwidth?.FeedbackAgeMs;
                var feedbackAt = age is >= 0 and < 6000
                    ? now - (long)(age.Value * Stopwatch.Frequency / 1000) : 0;
                var congested = queueLate || report.ScreenLoss >= 5 || feedbackAt != 0 && bandwidth?.State == "congested";
                outgoing.RecordFeedback(new PionScreenFeedback(now, feedbackAt, cap, videoSent || queueLate, congested,
                    sample.BitrateKbps, report.ScreenKeyframeHeadroomUntil));
            }
            else
            {
                var age = report.ScreenTargetAgeMs;
                var feedbackAt = age is >= 0 and < 6000 ? now - (long)(age.Value * Stopwatch.Frequency / 1000) : 0;
                outgoing.RecordFeedback(new PionScreenFeedback(now, feedbackAt, cap, sample.BitrateKbps > 0,
                    report.ScreenBandwidth?.State == "congested", sample.BitrateKbps,
                    report.ScreenKeyframeHeadroomUntil));
            }
            videoStreams.Add(ScreenDiagnostics("outbound", outgoing.Format, sample,
                report.ScreenLoss, outgoing.EncoderImplementation) with
            {
                ScreenEncoder = outgoing.GetEncoderDiagnostics(publication.IsVideoRequested)
            });
        }
        Volatile.Write(ref _screenTargetKbps, cap);
        // Statistics and immediate room cuts come from one ordered bridge writer.
        Volatile.Write(ref _roomBitrateCutKbps, 0);

        long? framesDecoded = null;
        if (subscription?.ScreenMeasurements is { } incoming)
        {
            var sample = incoming.TakeSample(now);
            framesDecoded = sample.ProcessedFrames;
            var decoder = incoming.Format.Codec == MediaVideoCodec.H264 ? "h264" : "libdav1d";
            videoStreams.Add(ScreenDiagnostics("inbound", incoming.Format, sample, null, decoder) with
            {
                DecodeRecoverySkips = incoming.DecodeRecoverySkips
            });
        }

        _telemetry.Update(report, tracks, adaptVideoRate: room, videoStreams, framesDecoded,
            subscription?.GetDecodeQueueDiagnostics());
    }

    private (int Fps, int BitrateKbps) GetScreenTarget(MediaVideoFormat format)
    {
        var cut = Volatile.Read(ref _roomBitrateCutKbps);
        var cap = Volatile.Read(ref _screenTargetKbps);
        if (cut > 0) cap = cap > 0 ? Math.Min(cap, cut) : cut;
        var bitrate = format.TargetBitrateKbps!.Value;
        return (format.FramesPerSecond!.Value, cap > 0 ? Math.Min(cap, bitrate) : bitrate);
    }

    private static MediaVideoStreamDiagnostics ScreenDiagnostics(string direction, MediaVideoFormat format,
        PionScreenSample sample, double? packetLossPercentage, string codecImplementation)
    {
        var inbound = direction == "inbound";
        var mimeType = format.Codec == MediaVideoCodec.H264 ? "video/H264" : "video/AV1";
        return new MediaVideoStreamDiagnostics($"screen-{direction}", direction, "screen", mimeType,
            (uint)format.Width, (uint)format.Height,
            inbound ? sample.ProcessedFramesPerSecond : sample.EncodedFramesPerSecond, sample.BitrateKbps,
            ScalabilityMode: null, Rid: null, Active: true, QualityLimitationReason: null,
            CodecImplementation: codecImplementation, sample.AverageProcessingMilliseconds,
            ReceivedFramesPerSecond: inbound ? sample.EncodedFramesPerSecond : null,
            PacketLossPercentage: packetLossPercentage);
    }
}
