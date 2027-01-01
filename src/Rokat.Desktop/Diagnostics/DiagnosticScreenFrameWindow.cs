using Rokat.Media;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Summarizes newly observed bridge events separately for sending and receiving screens.</summary>
internal sealed record DiagnosticScreenFrameWindow(bool Outbound, int ForwardedFrames, int DroppedFrames,
    long BuilderDiscardedPackets, double? MaxSendQueueMs, double? MaxAssemblyMs, double MaxPacketSpanMs,
    uint LastRtpTime, Dictionary<string, int>? DropReasons)
{
    public static DiagnosticScreenFrameWindow[]? Create(IReadOnlyList<MediaScreenFrameDiagnostics> frames, int start)
    {
        if (start == frames.Count) return null;

        return [.. frames.Skip(start).GroupBy(frame => frame.Outbound).Select(group =>
        {
            var forwarded = 0;
            var dropped = 0;
            var discardedPackets = 0L;
            var queueUs = 0L;
            var assemblyUs = 0L;
            var packetSpanUs = 0L;
            var lastRtpTime = 0U;
            Dictionary<string, int>? reasons = null;
            foreach (var frame in group)
            {
                if (frame.Dropped)
                {
                    dropped++;
                    var reason = frame.DropReason ?? "unknown";
                    reasons ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                }
                else forwarded++;

                discardedPackets += frame.PreviousDrops;
                queueUs = Math.Max(queueUs, frame.QueueUs);
                assemblyUs = Math.Max(assemblyUs, frame.AssemblyUs);
                packetSpanUs = Math.Max(packetSpanUs, frame.PacketSpanUs);
                lastRtpTime = frame.RtpTime;
            }

            return new DiagnosticScreenFrameWindow(group.Key, forwarded, dropped, discardedPackets,
                group.Key ? queueUs / 1000d : null, group.Key ? null : assemblyUs / 1000d,
                packetSpanUs / 1000d, lastRtpTime, reasons);
        })];
    }
}
