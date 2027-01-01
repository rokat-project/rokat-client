using System.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Tracks consecutive counters for one server and playback session, including late RTP corrections.</summary>
internal sealed class NetworkTrafficWindow
{
    private NetworkSample? _previous;

    public void Reset() => _previous = null;

    public (double? Upload, double? Download, double? Loss) Observe(NetworkSample current)
    {
        double? upload = null, download = null, loss = null;
        if (_previous is { } old && old.Server == current.Server && old.SessionId == current.SessionId)
        {
            var seconds = Stopwatch.GetElapsedTime(old.Timestamp, current.Timestamp).TotalSeconds;
            if (seconds > 0)
            {
                upload = Rate(current.Payload.Sent - old.Payload.Sent, old.Sent, current.Sent, seconds);
                download = Rate(current.Payload.Received - old.Payload.Received, old.Received, current.Received,
                    seconds);
            }

            var previousStreams = old.Receptions.GroupBy(stream => stream.StreamId)
                .ToDictionary(group => group.Key, group => group.First());
            var receptions = current.Receptions.ToArray();
            double receivedDelta = 0, lostDelta = 0;
            for (var index = 0; index < receptions.Length; index++)
            {
                var stream = receptions[index];
                if (!previousStreams.TryGetValue(stream.StreamId, out var prior)) continue;
                if (stream.TimestampMicroseconds is { } currentTime &&
                    prior.TimestampMicroseconds is { } previousTime && currentTime <= previousTime)
                {
                    // A stale report must not roll back the baseline used by the next sample.
                    receptions[index] = prior;
                    continue;
                }

                if (stream.PacketsReceived < prior.PacketsReceived) continue;
                receivedDelta += stream.PacketsReceived - prior.PacketsReceived;
                // Late RTP packets correct cumulative loss; preserve their signed correction across streams.
                lostDelta += stream.PacketsLost - prior.PacketsLost;
            }

            current = current with { Receptions = receptions };
            lostDelta = Math.Max(0, lostDelta);
            if (receivedDelta + lostDelta > 0) loss = 100 * lostDelta / (receivedDelta + lostDelta);
        }

        _previous = current;
        return (upload, download, loss);
    }

    private static double? Rate(long payload, ulong? before, ulong? after, double seconds)
    {
        return payload >= 0 && before is { } old && after is { } current && current >= old
            ? (payload + (double)(current - old)) * 8 / seconds / 1_000_000
            : null;
    }
}

/// <summary>Counter totals captured at a monotonic timestamp for one server and optional media session.</summary>
internal sealed record NetworkSample(
    ServerContextKey Server,
    Guid? SessionId,
    long Timestamp,
    NetworkTrafficSnapshot Payload,
    ulong? Sent,
    ulong? Received,
    IReadOnlyList<MediaRtpReceptionDiagnostics> Receptions);
