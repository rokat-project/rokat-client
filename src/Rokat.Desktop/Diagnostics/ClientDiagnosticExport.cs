using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Rokat.Client.Core.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media;
using Rokat.Media.Diagnostics;
using Rokat.Platform.Windows.Diagnostics;
using Serilog;

namespace Rokat.Desktop.Diagnostics;

/// <summary>Records bounded client history and writes a local archive from explicit diagnostic projections.</summary>
internal sealed class ClientDiagnosticExport
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    internal static ClientDiagnosticExport Shared { get; } = new();
    private readonly Recent<ClientOperationalDiagnostic> _operations = new(8192);
    private readonly Recent<ClientMediaDiagnosticSample> _media = new(460);
    private readonly Recent<MediaScreenFrameDiagnostics> _screenFrames = new(4096);
    private readonly Lock _screenFrameGate = new();
    private Guid? _screenCall;
    private IReadOnlyList<MediaScreenFrameDiagnostics>? _lastScreenFrameBatch;
    private readonly Recent<DiagnosticMediaState> _mediaStates = new(512);
    private readonly Recent<ClientTrafficDiagnostic> _traffic = new(460);
    private int _recording;

    internal static void StartRecording()
    {
        if (Interlocked.Exchange(ref Shared._recording, 1) != 0) return;

        ClientOperationalDiagnostics.DiagnosticRecorded += Shared.RecordOperation;
        ScreenKeyframeDiagnostics.DiagnosticRecorded += RecordScreenKeyframe;
    }

    private static void RecordScreenKeyframe(ScreenKeyframeDiagnostic value) => Log.Information(
        ClientDiagnosticLog.ScreenKeyframeTemplate, value.Action, value.Reason, value.RtpTime,
        value.CaptureRtpTime, value.PublisherSlot, value.EncoderBackend, value.NativeStatus);

    private void RecordOperation(ClientOperationalDiagnostic value)
    {
        _operations.Add(value with
        {
            RequestId = DiagnosticRequestId.Normalize(value.RequestId),
            ServerError = ApiErrorCodes.IsKnown(value.ServerError) ? value.ServerError : null
        });
        if (value.Stage is not null && value.Operation is ClientDiagnosticOperation.RealtimeRecovery or
                ClientDiagnosticOperation.RealtimeDisconnected)
            Log.Information(ClientDiagnosticLog.ConnectionRecoveryTemplate, value.Operation.ToString(),
                value.Stage, value.Reason, value.StatusCode, DiagnosticRequestId.Normalize(value.RequestId),
                value.Count, value.DurationMilliseconds);
    }

    internal static void RecordMediaState(MediaConnectionState state, MediaDisconnectReason? reason = null) =>
        Shared._mediaStates.Add(new DiagnosticMediaState(DateTimeOffset.UtcNow, state, reason));

    internal static void RecordMedia(MediaTransportDiagnostics value, bool camera, bool screen, bool screenAudio,
        Guid? directCallId)
    {
        var frameWindows = directCallId is { } call && value.ScreenFrames is { Count: > 0 } frames
            ? Shared.RecordScreenFrames(call, frames) : null;

        var isDirectCall = directCallId.HasValue;
        var sample = ClientMediaDiagnosticSample.Create(value, camera, screen, screenAudio, isDirectCall, frameWindows);
        Shared._media.Add(sample);
        if (!isDirectCall || sample.Video.Length == 0) return;

        var pair = sample.IcePairs.FirstOrDefault();
        var ice = sample.Transports.FirstOrDefault();
        var reception = sample.Reception.FirstOrDefault(stream => stream.Source == MediaTrackSource.Screen);
        var decodeQueue = sample.Queues.FirstOrDefault(queue => queue.Name == "video.decode");
        var bridgeQueue = sample.Queues.FirstOrDefault(queue => queue.Name == "pion-native-receive");
        foreach (var stream in sample.Video)
        {
            var inbound = stream.Direction == "inbound";
            Log.Information(
                "Direct call screen {Direction} {Width}x{Height} Codec={Codec} CodecImplementation={CodecImplementation} " +
                "Ice={Ice} Local={Local} Remote={Remote} " +
                "Protocol={Protocol} RttMs={RttMs:0.##} EncodedFps={EncodedFps:0.##} ReceivedFps={ReceivedFps:0.##} " +
                "DecodedFps={DecodedFps:0.##} BitrateKbps={BitrateKbps:0.#} CodecMs={CodecMs:0.##} " +
                "OutboundLossPercent={OutboundLossPercent:0.##} RtpReceived={RtpReceived} RtpLost={RtpLost} " +
                "BridgeDrops={BridgeDrops} DecodeDrops={DecodeDrops}",
                stream.Direction, stream.Width, stream.Height, stream.Codec, stream.CodecImplementation,
                ice?.IceState, pair?.LocalType, pair?.RemoteType,
                pair?.Protocol, sample.RoundTripMilliseconds, inbound ? null : stream.FramesPerSecond,
                stream.ReceivedFramesPerSecond, inbound ? stream.FramesPerSecond : null, stream.BitrateKbps,
                stream.AverageProcessingMilliseconds, stream.PacketLossPercentage,
                inbound ? reception?.PacketsReceived : null, inbound ? reception?.PacketsLost : null,
                bridgeQueue?.DroppedFrames, inbound ? decodeQueue?.DroppedFrames : null);

            var window = frameWindows?.FirstOrDefault(item => item.Outbound != inbound);
            if (inbound) LogScreenReceiveStages(stream, reception, decodeQueue, window);
            else LogScreenSendStages(sample, stream, window);
        }
    }

    private static void LogScreenSendStages(ClientMediaDiagnosticSample sample, DiagnosticVideo stream,
        DiagnosticScreenFrameWindow? window)
    {
        var capture = sample.Queues.FirstOrDefault(queue =>
            queue is { Name: "video.capture", Source: MediaTrackSource.Screen });
        var publication = sample.Queues.FirstOrDefault(queue =>
            queue is { Name: "video.publication", Source: MediaTrackSource.Screen });
        var encoder = stream.ScreenEncoder;
        Log.Information(
            "Direct call screen send stages Requested={Requested} ConfiguredFps={ConfiguredFps} " +
            "ConfiguredKbps={ConfiguredKbps} TargetFps={TargetFps} TargetKbps={TargetKbps} Encoder={Encoder} " +
            "CaptureProduced={CaptureProduced} CaptureRejected={CaptureRejected} CaptureDrops={CaptureDrops} " +
            "PublicationDrops={PublicationDrops} CadenceSkips={CadenceSkips} StaticSkips={StaticSkips} " +
            "EncoderSkips={EncoderSkips} " +
            "ManagedEncoderCreates={ManagedEncoderCreates} RateUpdates={RateUpdates} " +
            "RtpFramesSent={RtpFramesSent} " +
            "PacerDrops={PacerDrops} PacerDropReasons={PacerDropReasons} MaxPacerQueueMs={MaxPacerQueueMs:0.##} " +
            "MaxSendSpanMs={MaxSendSpanMs:0.##} LastRtpTime={LastRtpTime}",
            encoder?.Requested, encoder?.ConfiguredFps, encoder?.ConfiguredKbps, encoder?.TargetFps,
            encoder?.TargetKbps, stream.CodecImplementation, capture?.ProducedFrames, capture?.RejectedFrames,
            capture?.DroppedFrames, publication?.DroppedFrames, encoder?.CadenceSkips, encoder?.StaticSkips,
            encoder?.EncoderSkips,
            encoder?.ManagedEncoderCreates, encoder?.RateUpdates, window?.ForwardedFrames,
            window?.DroppedFrames,
            FormatDropReasons(window), window?.MaxSendQueueMs, window?.MaxPacketSpanMs, window?.LastRtpTime);

        if (encoder?.Bridge is { ManagedWriteCount: > 0 } bridge)
            Log.Information(
                "Direct call screen bridge timing StatsSamples={StatsSamples} Writes={Writes} " +
                "WriteMs={WriteMs:0.##} MaxWriteMs={MaxWriteMs:0.##} " +
                "DequeuedAcks={DequeuedAcks} DequeuedAckMs={DequeuedAckMs:0.##} MaxDequeuedAckMs={MaxDequeuedAckMs:0.##}",
                bridge.SampleWindowCount, bridge.ManagedWriteCount, bridge.ManagedWriteAverageMilliseconds,
                bridge.ManagedWriteMaximumMilliseconds,
                bridge.DequeuedAckCount, bridge.DequeuedAckAverageMilliseconds,
                bridge.DequeuedAckMaximumMilliseconds);

        if (sample.ScreenBandwidth is not { } bandwidth) return;
        Log.Information(
            "Direct call screen bandwidth ScreenCapKbps={ScreenCapKbps} MotionReferenceKbps={MotionReferenceKbps} " +
            "TwccAgeMs={TwccAgeMs:0.#} TransportTargetKbps={TargetKbps} CongestionState={CongestionState} " +
            "Decision={Decision} LossPct={LossPct} QueueGrowthMs={QueueGrowthMs} ProbePaddingKbps={ProbePaddingKbps} AudioRateKbps={AudioRateKbps} AudioReserveKbps={AudioReserveKbps}",
            bandwidth.ScreenCapKbps, encoder?.MotionReferenceKbps, bandwidth.FeedbackAgeMs, bandwidth.TargetKbps,
            bandwidth.State, bandwidth.DecisionReason, bandwidth.LossPercent, bandwidth.QueueGrowthMs, bandwidth.ProbeKbps, bandwidth.AudioRateKbps, bandwidth.AudioReserveKbps);
    }

    private static void LogScreenReceiveStages(DiagnosticVideo stream, DiagnosticRtp? reception,
        DiagnosticQueue? decodeQueue, DiagnosticScreenFrameWindow? window) => Log.Information(
        "Direct call screen receive stages RtpJitterMs={RtpJitterMs:0.##} BridgeFramesForwarded={BridgeFramesForwarded} " +
        "ReceiveDrops={ReceiveDrops} ReceiveDropReasons={ReceiveDropReasons} " +
        "BuilderDiscardedPackets={BuilderDiscardedPackets} MaxAssemblyMs={MaxAssemblyMs:0.##} " +
        "MaxReceiveSpanMs={MaxReceiveSpanMs:0.##} LastRtpTime={LastRtpTime} " +
        "DecodeQueueFrames={DecodeQueueFrames} DecodeRecoverySkips={DecodeRecoverySkips}",
        reception?.JitterMilliseconds, window?.ForwardedFrames, window?.DroppedFrames, FormatDropReasons(window),
        window?.BuilderDiscardedPackets, window?.MaxAssemblyMs, window?.MaxPacketSpanMs, window?.LastRtpTime,
        decodeQueue?.DepthFrames, stream.DecodeRecoverySkips);

    private static string? FormatDropReasons(DiagnosticScreenFrameWindow? window) => window?.DropReasons is { } reasons
        ? string.Join(",", reasons.Select(reason => $"{reason.Key}={reason.Value}")) : null;

    private DiagnosticScreenFrameWindow[]? RecordScreenFrames(Guid callId, IReadOnlyList<MediaScreenFrameDiagnostics> frames)
    {
        int start;
        lock (_screenFrameGate)
        {
            start = 0;
            if (_screenCall == callId && _lastScreenFrameBatch is { } previous)
            {
                if (ReferenceEquals(previous, frames)) return null;
                var last = previous[^1];
                for (var index = frames.Count - 1; index >= 0; index--)
                {
                    if (frames[index] != last) continue;
                    start = index + 1;
                    break;
                }
            }

            _screenCall = callId;
            _lastScreenFrameBatch = frames;
            for (var index = start; index < frames.Count; index++) _screenFrames.Add(frames[index]);
        }

        return DiagnosticScreenFrameWindow.Create(frames, start);
    }

    internal static void RecordTraffic(NetworkTrafficSnapshot payload, double? upload, double? download, double? loss) =>
        Shared._traffic.Add(new ClientTrafficDiagnostic(DateTimeOffset.UtcNow, payload.Sent, payload.Received,
            upload, download, loss));

    /// <summary>Returns whether a source failed to collect. Normal offline and no-room states are described in the manifest.</summary>
    internal Task<bool> ExportAsync(Stream destination, bool includeServerAddress, Uri? serverAddress,
        CancellationToken cancellationToken = default)
    {
        var server = ClientApplicationAddressPolicy.IsValidHttpOrigin(serverAddress)
            ? serverAddress : null;
        return Task.Run(async () =>
        {
            var failures = await WriteAsync(destination, server, includeServerAddress, cancellationToken)
                .ConfigureAwait(false);
            if (failures.Count != 0)
                Log.Warning("Client diagnostic collection was partial. Operation={Operation} FailedSections={FailedSections}",
                    "ExportClientDiagnostics", failures.Select(entry => $"{entry.Key}:{entry.Value}").ToArray());
            return failures.Count != 0;
        }, cancellationToken);
    }

    private async Task<Dictionary<string, string>> WriteAsync(Stream destination, Uri? server, bool includeServerAddress,
        CancellationToken cancellationToken)
    {
        var time = DateTimeOffset.UtcNow;
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = new Dictionary<string, string>(StringComparer.Ordinal);
        var json = ClientDiagnosticJsonContext.Default;
        await using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        var windowsTask = WindowsDiagnosticData.ReadAsync(cancellationToken);
        var networkTask = server is null ? null :
            ClientDiagnosticNetworkProbe.ReadAsync(server, includeServerAddress, cancellationToken);

        await CollectAsync("client", async () =>
        {
            await WriteJsonAsync("client.json", ReadClient(), json.ClientSystemDiagnostic).ConfigureAwait(false);
            return "collected";
        }).ConfigureAwait(false);

        await CollectAsync("logs", async () =>
            await ClientDiagnosticLog.AddFilesAsync(archive, cancellationToken).ConfigureAwait(false) > 0
                ? "collected" : "noEntries").ConfigureAwait(false);

        await CollectAsync("audioDevices", async () =>
        {
            var preferences = DesktopAudioPreferences.Load();
            await WriteJsonAsync("audio-devices.json", WindowsDiagnosticData.ReadAudio(preferences.InputId,
                preferences.OutputId), json.WindowsAudioDiagnostic).ConfigureAwait(false);
            return "collected";
        }).ConfigureAwait(false);

        var operations = _operations.Snapshot();
        var states = _mediaStates.Snapshot();
        var media = _media.Snapshot();
        var screenFrames = _screenFrames.Snapshot();
        var traffic = _traffic.Snapshot();
        await WriteJsonAsync("history/client-operations.json", operations, json.ClientOperationalDiagnosticArray)
            .ConfigureAwait(false);
        await WriteJsonAsync("history/media-states.json", states, json.DiagnosticMediaStateArray)
            .ConfigureAwait(false);
        await WriteJsonAsync("history/media.json", media, json.ClientMediaDiagnosticSampleArray).ConfigureAwait(false);
        await WriteJsonAsync("history/screen-frames.json", screenFrames, json.MediaScreenFrameDiagnosticsArray)
            .ConfigureAwait(false);
        await WriteJsonAsync("history/traffic.json", traffic, json.ClientTrafficDiagnosticArray).ConfigureAwait(false);
        sections["operations"] = operations.Length > 0 ? "collected" : "noEntries";
        sections["traffic"] = traffic.Length > 0 ? "collected" : "noEntries";
        sections["mediaStates"] = states.Length > 0 ? "collected" : "noEntries";
        sections["media"] = media.Length > 0 ? "collected" : "noRecentMediaSample";
        sections["screenFrames"] = screenFrames.Length > 0 ? "collected" : "noRecentMediaSample";

        if (networkTask is null)
            sections["network"] = "noServerAttempt";
        else
            await CollectAsync("network", async () =>
            {
                await WriteJsonAsync("network.json", await networkTask.ConfigureAwait(false),
                    json.ClientDiagnosticNetwork).ConfigureAwait(false);
                return "collected";
            }).ConfigureAwait(false);

        await CollectAsync("windows", async () =>
        {
            var windows = await windowsTask.ConfigureAwait(false);
            await WriteJsonAsync("windows.json", windows, json.WindowsDiagnosticSnapshot).ConfigureAwait(false);
            return windows is { HardwareAvailable: true, CrashEventsAvailable: true } ? "collected" : "unavailable";
        }).ConfigureAwait(false);

        var manifest = new ClientDiagnosticManifest(1, time, (int)Retention.TotalMinutes,
            includeServerAddress && server is not null, sections, failures,
            [.. operations.Where(value => value.Error is not null and not ClientDiagnosticError.Cancelled)
                .TakeLast(20).Reverse()]);
        await WriteJsonAsync("manifest.json", manifest, json.ClientDiagnosticManifest).ConfigureAwait(false);
        return failures;

        async Task CollectAsync(string name, Func<Task<string>> collect)
        {
            try
            {
                var status = await collect().ConfigureAwait(false);
                sections[name] = status;
                if (status == "unavailable") failures[name] = "SourceUnavailable";
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                                          error is IOException or UnauthorizedAccessException or
                                              InvalidOperationException or System.ComponentModel.Win32Exception or COMException)
            {
                sections[name] = "unavailable";
                failures[name] = error.GetType().Name;
            }
        }

        async Task WriteJsonAsync<T>(string file, T data, JsonTypeInfo<T> info)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var output = await archive.CreateEntry(file, CompressionLevel.Fastest)
                .OpenAsync(cancellationToken).ConfigureAwait(false);
            await JsonSerializer.SerializeAsync(output, data, info, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ClientSystemDiagnostic ReadClient()
    {
        using var process = Process.GetCurrentProcess();
        var assembly = typeof(ClientDiagnosticExport).Assembly;
        var version = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
        long? freeDisk = null;
        try
        {
            if (Path.GetPathRoot(DesktopDataDirectory.Root) is { Length: > 0 } root)
                freeDisk = new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        var shell = DesktopShellPreferences.Load();
        var sound = DesktopAudioPreferences.Load();
        var screen = ScreenStreamPreferences.Load();
        return new ClientSystemDiagnostic(version?.InformationalVersion ?? assembly.GetName().Version?.ToString(),
            Environment.OSVersion.Version.ToString(), RuntimeInformation.OSArchitecture.ToString(),
            RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount, process.WorkingSet64, process.PrivateMemorySize64, GC.GetTotalMemory(false),
            process.TotalProcessorTime.TotalMilliseconds, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds,
            freeDisk, shell.PerformanceModeEnabled, shell.AnimationsEnabled, shell.AutomaticUiScalingEnabled,
            shell.UiTextScalePercent, shell.AutoConnectLastServer, sound.InputId == "default", sound.OutputId == "default",
            sound.MicrophoneGainPercent, sound.OutputGainPercent, sound.AutomaticSoundLevelingEnabled,
            sound.SpeechActivationEnabled, sound.SpeechActivationThreshold, sound.PushToTalk, sound.DpdfNetEnabled,
            sound.DpdfNetAttenuationLimitDb, sound.WebRtc, screen.ResolutionHeight, screen.FramesPerSecond,
            screen.BitrateKbps);
    }

    /// <summary>Keeps the most recent observations by elapsed time, independent of clock corrections.</summary>
    private sealed class Recent<T>(int capacity)
    {
        private readonly Lock _gate = new();
        private readonly Queue<(long Timestamp, T Value)> _entries = new();

        internal void Add(T value)
        {
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                RemoveExpired(now);
                if (_entries.Count >= capacity) _entries.Dequeue();
                _entries.Enqueue((now, value));
            }
        }

        internal T[] Snapshot()
        {
            lock (_gate)
            {
                RemoveExpired(Stopwatch.GetTimestamp());
                return [.. _entries.Select(entry => entry.Value)];
            }
        }

        private void RemoveExpired(long now)
        {
            while (_entries.TryPeek(out var entry) &&
                   Stopwatch.GetElapsedTime(entry.Timestamp, now) > Retention) _entries.Dequeue();
        }
    }
}

internal sealed record ClientDiagnosticManifest(int FormatVersion, DateTimeOffset CollectedAtUtc, int HistoryMinutes,
    bool IncludesServerAddress, Dictionary<string, string> Sections, Dictionary<string, string> SectionFailures,
    ClientOperationalDiagnostic[] RecentErrors);

internal sealed record ClientTrafficDiagnostic(DateTimeOffset TimeUtc, long ApplicationBytesSent,
    long ApplicationBytesReceived, double? UploadMbps, double? DownloadMbps, double? PacketLossPercent);

internal sealed record ClientSystemDiagnostic(string? Build, string WindowsVersion, string OsArchitecture,
    string ProcessArchitecture, string Runtime, int LogicalProcessors, long WorkingSetBytes, long PrivateBytes,
    long ManagedHeapBytes, double CpuMilliseconds, double UptimeSeconds, long? FreeDiskBytes, bool PerformanceMode,
    bool Animations, bool AutomaticUiScaling, int UiTextScalePercent, bool AutoConnect,
    bool DefaultInput, bool DefaultOutput, double MicrophoneGainPercent, double OutputGainPercent,
    bool AutomaticSoundLeveling, bool SpeechActivation, double SpeechActivationThreshold, bool PushToTalk,
    bool NeuralNoiseSuppression, double NeuralAttenuationLimitDb, Media.Audio.WebRtcProcessingSettings WebRtc,
    int ScreenHeight, int ScreenFramesPerSecond, int ScreenBitrateKbps);

/// <summary>Serializes only the diagnostics schema and supports the Windows Native AOT build.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(ClientDiagnosticManifest))]
[JsonSerializable(typeof(ClientSystemDiagnostic))]
[JsonSerializable(typeof(ClientDiagnosticNetwork))]
[JsonSerializable(typeof(ClientOperationalDiagnostic[]))]
[JsonSerializable(typeof(DiagnosticMediaState[]))]
[JsonSerializable(typeof(ClientMediaDiagnosticSample[]))]
[JsonSerializable(typeof(MediaScreenFrameDiagnostics[]))]
[JsonSerializable(typeof(ClientTrafficDiagnostic[]))]
[JsonSerializable(typeof(WindowsDiagnosticSnapshot))]
[JsonSerializable(typeof(WindowsAudioDiagnostic))]
internal sealed partial class ClientDiagnosticJsonContext : JsonSerializerContext;
