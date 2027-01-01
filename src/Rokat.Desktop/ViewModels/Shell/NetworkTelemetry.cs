using System.Diagnostics;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Desktop.Diagnostics;
using Rokat.Media;
using Rokat.Media.Diagnostics;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Polls diagnostics away from the UI and publishes readings only for the still-selected session.</summary>
internal sealed class NetworkTelemetry(NetworkTrafficMeter traffic, Func<ServerContextEntry?> currentContext,
    Func<Voice.VoiceViewModel?> currentVoice, ILogger logger, Action<NetworkReading?> publish)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var counters = new NetworkTrafficWindow();
        (Guid? InstanceId, Guid? ChannelId, Guid? SessionId) diagnosticTarget = default;
        var failedMediaSamples = 0L;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            do
            {
                var selected = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var voice = currentVoice();
                    return (Entry: currentContext(), Voice: voice, Playback: voice?.PlaybackSession,
                        Camera: voice?.Video?.CameraPublishing == true,
                        Screen: voice?.Video?.ScreenPublishing == true,
                        ScreenAudio: voice?.Video?.ScreenAudioPublishing == true);
                });
                var target = (selected.Playback?.Server.InstanceId, selected.Playback?.ChannelId,
                    selected.Playback?.SessionId);
                if (diagnosticTarget != target)
                {
                    diagnosticTarget = target;
                    failedMediaSamples = 0;
                }

                MediaTransportDiagnostics? media = null;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    if (target.SessionId is not null && selected.Voice is { } voice)
                    {
                        media = await voice.ReadNetworkDiagnosticsAsync(timeout.Token).ConfigureAwait(false);
                        if (voice.PlaybackSession?.SessionId == target.SessionId && media is not null &&
                            DateTimeOffset.UtcNow - media.CapturedAt <= TimeSpan.FromSeconds(10))
                        {
                            if (failedMediaSamples > 0)
                                logger.Information(
                                    "Media diagnostics resumed. InstanceId={InstanceId} ChannelId={ChannelId} Count={Count}",
                                    diagnosticTarget.InstanceId, diagnosticTarget.ChannelId, failedMediaSamples);
                            failedMediaSamples = 0;
                            ClientDiagnosticExport.RecordMedia(media, selected.Camera, selected.Screen,
                                selected.ScreenAudio, selected.Playback?.ChannelId == Guid.Empty
                                    ? target.SessionId : null);
                        }
                        else media = null;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    media = null;
                    if (selected.Voice?.PlaybackSession?.SessionId == target.SessionId && failedMediaSamples++ == 0)
                        ClientFailureDiagnostics.Record(error, "Media.QosSampling",
                            stage: "ReadTransportDiagnostics",
                            instanceId: diagnosticTarget.InstanceId, channelId: diagnosticTarget.ChannelId,
                            sessionId: diagnosticTarget.SessionId);
                }

                if (selected.Entry is not { IsConnected: true } entry)
                {
                    counters.Reset();
                    await Dispatcher.UIThread.InvokeAsync(() => publish(null));
                    continue;
                }

                var key = entry.Key;
                var hasMedia = selected.Playback?.Server == key;
                var sessionId = hasMedia ? target.SessionId : null;
                if (!hasMedia) media = null;
                var ping = media?.RoundTripMilliseconds;
                var payload = traffic.Read(entry.ServerAddress);
                ulong? sent = !hasMedia
                    ? 0
                    : media is { IceTransports.Count: > 0 }
                        ? media.IceTransports.Aggregate(0UL, (sum, item) => sum + item.BytesSent)
                        : null;
                ulong? received = !hasMedia
                    ? 0
                    : media is { IceTransports.Count: > 0 }
                        ? media.IceTransports.Aggregate(0UL, (sum, item) => sum + item.BytesReceived)
                        : null;
                var current = new NetworkSample(key, sessionId, Stopwatch.GetTimestamp(), payload, sent, received,
                    media?.RtpReceptions ?? []);
                var (upload, download, loss) = counters.Observe(current);
                ClientDiagnosticExport.RecordTraffic(current.Payload, upload, download, loss);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var activePlayback = currentVoice()?.PlaybackSession;
                    var active = currentContext();
                    Guid? activeSessionId = activePlayback?.Server == key ? activePlayback.SessionId : null;
                    if (active?.Key != key || activeSessionId != sessionId || !active.IsConnected) return;
                    publish(ping is null && loss is null && upload is null && download is null
                        ? null
                        : new NetworkReading(ping, loss, upload, download));
                });
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "NetworkTelemetry");
        }
    }
}

/// <summary>Available measurements for a single status bar update.</summary>
internal readonly record struct NetworkReading(double? Ping, double? Loss, double? Upload, double? Download);
