using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Rokat.Media.Diagnostics;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Pion.Tracks;
using Rokat.Media.Pion.Transport;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Connection;

/// <summary>Owns one assigned slot, its signaling commands, local publications and remote subscriptions.</summary>
internal sealed partial class PionConnection(PionBridge bridge, PionOpus opus, PionVideoCodec video,
    Action<PionSubscription> subscribed, Action<PionSubscription> unsubscribed,
    Action<long, MediaRemoteTrack[]> tracksChanged,
    Action<PionConnection, bool> connectivityChanged, Action<PionConnection> closed) : IAsyncDisposable
{
    private const byte DirectRestartFrame = 21;
    private const byte RoomBitrateCutFrame = 36;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TransportClose _transportClose = new();
    private readonly SemaphoreSlim _controls = new(1);
    private readonly SemaphoreSlim _catalog = new(1);
    private readonly SemaphoreSlim _publications = new(1);
    private readonly ConcurrentDictionary<MediaTrackSource, PionPublication> _local = new();
    private int _requestedVideo = (1 << 2) | (1 << 3);
    private int _cameraKeyframeRequested;
    private string? _screenKeyframeRequest;
    private readonly Channel<PionRosterTrack[]> _rosters = Channel.CreateBounded<PionRosterTrack[]>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<bool> _microphoneStateChanged = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private TaskCompletionSource<PionNotification>? _ack;
    private TaskCompletionSource? _iceRecovery;
    private TaskCompletionSource<byte[]>? _directRestartReply;
    private PionReady? _ready;
    private Action<bool?>? _directRoute;
    private RemoteRoute[] _routes = [];
    private PionSubscription?[] _subscriptions = [];
    private MediaRemoteTrack[] _tracks = [];
    private MediaVideoTarget? _selected;
    private MediaVideoDisplaySize? _videoDisplaySize;
    private string? _thumbnail;
    private bool _videoEnabled = true;
    private long _revision;
    private Task _reader = Task.CompletedTask;
    private Task _catalogReader = Task.CompletedTask;
    private Task _microphoneStateWriter = Task.CompletedTask;
    private DirectNegotiation? _directNegotiation;
    private readonly PionTelemetry _telemetry = new();

    public MediaVideoTarget? SelectedVideoTarget => Volatile.Read(ref _selected);
    public bool IsPublicationActive(IMediaPublication publication) =>
        !_lifetime.IsCancellationRequested && _local.TryGetValue(publication.Source, out var current) &&
        ReferenceEquals(current, publication) && current.IsPumping;
    public MediaRemoteTrack[] Tracks => Volatile.Read(ref _tracks);
    public MediaTransportDiagnostics Diagnostics => _telemetry.Latest;

    public Task RequestIceRestartAsync(CancellationToken cancellationToken) =>
        bridge.SendAsync(17, new byte[] { 0 }, cancellationToken);
    public Task SetDirectMediaPausedAsync(bool paused, CancellationToken cancellationToken)
    {
        return _directRoute is not null
            ? bridge.SendAsync(35, new[] { paused ? (byte)1 : (byte)0 }, cancellationToken)
            : throw new InvalidOperationException("A direct call is required.");
    }

    public IReadOnlyList<IMediaSubscription> Subscriptions => (PionSubscription[])[.. Volatile.Read(ref _subscriptions)
        .OfType<PionSubscription>()];

    public async Task NegotiateAsync(Uri address, string token, Guid instanceId, string identityKey, string? lanServerHost, CancellationToken ct)
    {
        await bridge.SendJsonAsync(1, new PionConnect(address.ToString(), token, instanceId, identityKey, lanServerHost), PionJsonContext.Default.PionConnect, ct)
            .ConfigureAwait(false);
        using var reply = await bridge.ReceiveAsync(ct).ConfigureAwait(false);
        var ready = ReadRoomAssignment(reply);
        _ready = ready;
        _subscriptions = new PionSubscription?[ready.RoomSize * ready.SourceCount];
    }

    internal static PionReady ReadRoomAssignment(PionMessage reply)
    {
        if (reply.Kind != 1 || JsonSerializer.Deserialize(reply.Payload, PionJsonContext.Default.PionReady) is not { } ready ||
            ready.RoomSize is < 2 or > 32 || ready.Slot < 0 || ready.Slot >= ready.RoomSize ||
            ready.SourceCount is not (3 or 4))
            throw new InvalidDataException("Pion bridge did not confirm its room slot.");
        return ready;
    }

    public async Task NegotiateDirectAsync(PionDirectCall call, CancellationToken ct)
    {
        _directRoute = call.RouteChanged;
        var negotiation = _directNegotiation = new DirectNegotiation(call.LocalCandidate);
        _ready = new PionReady(0, 2, 3);
        _subscriptions = new PionSubscription?[6];
        _reader = Task.Run(ReadBridgeAsync, CancellationToken.None);
        Interlocked.Exchange(ref _requestedVideo, 0);
        await bridge.SendJsonAsync(11, new PionDirectConnect(call.PeerId, call.RemoteOffer, call.IceServers, call.LanServerHost),
            PionJsonContext.Default.PionDirectConnect, ct).ConfigureAwait(false);
        call.CandidateReady((candidate, token) =>
            bridge.SendJsonAsync(22, candidate, PionJsonContext.Default.PionDirectIceCandidate, token));
        var description = await negotiation.Description.Reader.ReadAsync(ct).ConfigureAwait(false);
        if (description.Kind != 108)
            throw new InvalidDataException("Pion bridge did not provide a direct-call description.");
        var answer = await call.ExchangeDescription(Encoding.UTF8.GetString(description.Payload), ct)
            .ConfigureAwait(false);
        if (call.RemoteOffer is null)
        {
            if (string.IsNullOrWhiteSpace(answer))
                throw new InvalidDataException("A direct-call answer is required.");
            await bridge.SendAsync(12, Encoding.UTF8.GetBytes(answer), ct).ConfigureAwait(false);
        }

        var ready = await negotiation.Ready.Reader.ReadAsync(ct).ConfigureAwait(false);
        if (ready is not { Kind: 11, Payload: [1] })
            throw new InvalidDataException("Pion bridge did not confirm the direct call.");
    }

    /// <summary>Delivers the initial SDP and readiness while the same reader handles candidate and media events.</summary>
    private sealed class DirectNegotiation(Action<PionDirectIceCandidate> localCandidate)
    {
        public Action<PionDirectIceCandidate> LocalCandidate { get; } = localCandidate;
        public Channel<PionMessage> Description { get; } = Channel.CreateBounded<PionMessage>(1);
        public Channel<PionMessage> Ready { get; } = Channel.CreateBounded<PionMessage>(1);
        public TaskCompletionSource Activated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private bool TryReadDirectRoute(PionMessage packet)
    {
        if (_directRoute is null || packet.Kind != 109) return false;
        _directRoute(packet.Payload switch
        {
            [1] => false,
            [2] => true,
            _ => null
        });
        return true;
    }

    internal async Task<byte[]> ExchangeDirectRestartAsync(PionDirectRestart request, CancellationToken ct)
    {
        if (_directRoute is null) throw new InvalidOperationException("A direct call is required for this ICE restart.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _directRestartReply, reply, null) is not null)
            throw new InvalidOperationException("A direct-call ICE command is already in progress.");
        try
        {
            await bridge.SendJsonAsync(DirectRestartFrame, request, PionJsonContext.Default.PionDirectRestart,
                cancellation.Token).ConfigureAwait(false);
            return await reply.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _directRestartReply, null);
        }
    }

    public void Start()
    {
        _catalogReader = Task.Run(ReadRostersAsync);
        if (_directNegotiation is { } negotiation) negotiation.Activated.TrySetResult();
        else
        {
            _microphoneStateWriter = Task.Run(WriteMicrophoneStateAsync);
            _reader = Task.Run(ReadBridgeAsync);
        }
    }

    public Task<IMediaPublication> PublishAudioAsync(MediaTrackSource source, string name, MediaAudioFormat format,
        IAsyncEnumerable<AudioFrame> frames, Func<MediaAudioTransmitPermit>? permit, CancellationToken ct)
    {
        format.Validate();
        if (source is not (MediaTrackSource.Microphone or MediaTrackSource.ScreenAudio) ||
            format.SampleRate != PionOpus.SampleRate || format.Channels != (source == MediaTrackSource.Microphone ? 1 : 2))
            throw new NotSupportedException("Pion supports 48 kHz mono microphone and stereo screen audio.");
        return AddPublicationAsync(source, name, (publication, lifetime) =>
            publication.PumpAudioAsync(bridge, opus, format, frames, permit, lifetime), ct);
    }

    public Task<IMediaPublication> PublishVideoAsync(MediaTrackSource source, string name, MediaVideoFormat format,
        IAsyncEnumerable<VideoFrame> frames, CancellationToken ct)
    {
        if (source is not (MediaTrackSource.Screen or MediaTrackSource.Camera))
            throw new NotSupportedException("Pion video publication supports screen sharing and camera.");
        if (source == MediaTrackSource.Camera && format.Codec != MediaVideoCodec.Av1)
            throw new NotSupportedException("Pion camera publication requires AV1.");
        format = format with
        {
            FramesPerSecond = format.FramesPerSecond ??
            (source == MediaTrackSource.Camera ? 30 : 10),
            TargetBitrateKbps = format.TargetBitrateKbps ??
            (source == MediaTrackSource.Camera ? 1500 : 500)
        };
        if (source == MediaTrackSource.Camera)
            format = format with { Width = format.Width & ~7, Height = format.Height & ~7 };
        format.Validate();
        var sourceCount = _ready?.SourceCount ?? 0;
        if (SourceIndex(source) >= sourceCount)
            throw new NotSupportedException($"The negotiated Pion profile does not include {source} video.");
        return AddPublicationAsync(source, name, (publication, lifetime) =>
            publication.PumpVideoAsync(bridge, video, format, frames,
                () => source == MediaTrackSource.Screen
                    ? GetScreenTarget(format)
                    : (Math.Max(1, format.FramesPerSecond!.Value / _telemetry.VideoDivisor),
                        format.TargetBitrateKbps!.Value),
                () => source == MediaTrackSource.Screen
                    ? Interlocked.Exchange(ref _screenKeyframeRequest, null)
                    : TakeCameraKeyframeRequest(),
                source == MediaTrackSource.Screen && _directRoute is not null, lifetime), ct,
            new PionControl("publish", SourceName(source), true, Width: format.Width, Height: format.Height,
                FramesPerSecond: format.FramesPerSecond, TargetBitrateKbps: format.TargetBitrateKbps,
                Codec: source == MediaTrackSource.Screen ? format.Codec == MediaVideoCodec.H264 ? "h264" : "av1" : null,
                ScreenPreviewId: source == MediaTrackSource.Screen && _directNegotiation is null &&
                                 frames is ScreenPublicationFrames ? Guid.NewGuid() : null),
            source == MediaTrackSource.Screen ? format : null);
    }

    public Task SetVideoEnabledAsync(bool enabled, CancellationToken ct) =>
        UpdateCatalogAsync(() => _videoEnabled = enabled, ct, hasChange: () => _videoEnabled != enabled);

    public Task SetVideoDisplaySizeAsync(MediaVideoDisplaySize? size, CancellationToken ct) =>
        UpdateCatalogAsync(() => _videoDisplaySize = size, ct, hasChange: () => _videoDisplaySize != size);

    public Task SelectVideoAsync(MediaVideoTarget? target, CancellationToken ct) => UpdateCatalogAsync(() =>
    {
        Volatile.Write(ref _selected, target);
        _thumbnail = null;
    }, ct, hasChange: () => _selected != target || _thumbnail is not null);

    public Task SetThumbnailAsync(string? trackId, CancellationToken ct) =>
        UpdateCatalogAsync(() => _thumbnail = trackId, ct, hasChange: () => _thumbnail != trackId);

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await bridge.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(_reader, _catalogReader, _microphoneStateWriter).ConfigureAwait(false);

        await _publications.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        PionPublication[] publications;
        try { publications = [.. _local.Values]; }
        finally { _publications.Release(); }
        foreach (var publication in publications) await publication.DisposeAsync().ConfigureAwait(false);

        await _catalog.WaitAsync().ConfigureAwait(false);
        try
        {
            var subscriptions = Interlocked.Exchange(ref _subscriptions, []);
            foreach (var subscription in subscriptions.OfType<PionSubscription>())
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
                unsubscribed(subscription);
            }
            Volatile.Write(ref _tracks, []);
        }
        finally
        {
            _catalog.Release();
        }
    }

    private async Task<IMediaPublication> AddPublicationAsync(MediaTrackSource source, string name,
        Func<PionPublication, CancellationToken, Task> pump, CancellationToken ct, PionControl? publishControl = null,
        MediaVideoFormat? diagnosticFormat = null)
    {
        await _publications.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_local.ContainsKey(source)) throw new InvalidOperationException("The media source is already published.");
            var granted = await ControlAsync(publishControl ?? new PionControl("publish", SourceName(source), true), ct)
                .ConfigureAwait(false);
            // ControlAsync must drain the acknowledgement even if the caller cancelled after sending.
            // Undo the grant before opening the capture source, while still holding the publication lock.
            if (ct.IsCancellationRequested)
            {
                if (granted) await UnpublishAsync(source).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            if (!granted) throw new InvalidOperationException("The server denied the Pion publication.");

            var publication = new PionPublication(source, name, async () =>
            {
                await _publications.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await UnpublishAsync(source).ConfigureAwait(false);
                }
                finally
                {
                    _local.TryRemove(source, out _);
                    _publications.Release();
                }
            }, diagnosticFormat,
                source == MediaTrackSource.Microphone && _directNegotiation is null
                    ? SignalMicrophoneStateChange : null,
                _lifetime.Token, publishControl?.ScreenPreviewId);
            if (!_local.TryAdd(source, publication)) throw new InvalidOperationException("The media source is already published.");
            if (source is MediaTrackSource.Screen or MediaTrackSource.Camera)
                publication.SetVideoDemand((Volatile.Read(ref _requestedVideo) & (1 << SourceIndex(source))) != 0);
            publication.Start(lifetime => pump(publication, lifetime));
            return publication;
        }
        finally
        {
            _publications.Release();
        }
    }

    private async Task UnpublishAsync(MediaTrackSource source)
    {
        if (!_lifetime.IsCancellationRequested)
            await ControlAsync(new PionControl("publish", SourceName(source), false), _lifetime.Token)
                .ConfigureAwait(false);
    }

    private void SignalMicrophoneStateChange() => _microphoneStateChanged.Writer.TryWrite(true);

    private async Task WriteMicrophoneStateAsync()
    {
        var ct = _lifetime.Token;
        PionPublication? lastPublication = null;
        bool? lastMuted = null;
        try
        {
            await foreach (var _ in _microphoneStateChanged.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _publications.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Report the current publication only. The same lock orders this send with unpublish.
                    if (!_local.TryGetValue(MediaTrackSource.Microphone, out var publication) ||
                        publication.MicrophoneMuted is not { } muted ||
                        (ReferenceEquals(lastPublication, publication) && lastMuted == muted)) continue;
                    await bridge.SendJsonAsync(2, new PionMicrophoneState("microphone-state", muted),
                        PionJsonContext.Default.PionMicrophoneState, ct).ConfigureAwait(false);
                    lastPublication = publication;
                    lastMuted = muted;
                }
                finally
                {
                    _publications.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) System.Diagnostics.Debug.WriteLine(error);
        }
    }

    private string? TakeCameraKeyframeRequest() =>
        Interlocked.Exchange(ref _cameraKeyframeRequested, 0) != 0 ? "remotePli" : null;

    private void RequestScreenKeyframe(string reason)
    {
        var pending = Interlocked.CompareExchange(ref _screenKeyframeRequest, reason, null);
        ScreenKeyframeDiagnostics.Record(pending is null ? "requested" : "coalesced", reason);
    }

    private async Task ReadBridgeAsync()
    {
        var ct = _lifetime.Token;
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await bridge.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet.Kind is >= 3 and <= 6)
                {
                    var sourceKind = packet.Kind - 3;
                    if (packet.Data.Length > 1 && packet.Data.Span[0] < _ready!.RoomSize &&
                        sourceKind < _ready.SourceCount)
                    {
                        var routes = Volatile.Read(ref _subscriptions);
                        var index = packet.Data.Span[0] * _ready.SourceCount + sourceKind;
                        if (Volatile.Read(ref routes[index]) is { } subscription)
                        {
                            subscription.Enqueue(packet);
                            continue;
                        }
                    }
                    packet.Dispose();
                    continue;
                }
                switch (packet.Kind)
                {
                    case 108:
                        {
                            if (_directNegotiation?.Description.Writer.TryWrite(packet) != true)
                                throw new InvalidDataException("Unexpected duplicate direct-call description.");
                            continue;
                        }
                    case 110:
                        {
                            var candidate = JsonSerializer.Deserialize(packet.Payload, PionJsonContext.Default.PionDirectIceCandidate);
                            if (candidate?.Candidate is null || string.IsNullOrEmpty(candidate.UsernameFragment))
                                throw new InvalidDataException("Pion bridge returned an invalid ICE candidate.");
                            _directNegotiation?.LocalCandidate(candidate);
                            continue;
                        }
                    case 11:
                        {
                            if (_directNegotiation?.Ready.Writer.TryWrite(packet) != true)
                                throw new InvalidDataException("Unexpected duplicate direct-call readiness event.");
                            // Deliver subsequent media and shutdown only after the session publishes this connection.
                            await _directNegotiation.Activated.Task.WaitAsync(ct).ConfigureAwait(false);
                            continue;
                        }
                }
                if (TryReadDirectRoute(packet)) continue;
                if (packet.Kind == DirectRestartFrame)
                {
                    Volatile.Read(ref _directRestartReply)?.TrySetResult(packet.Payload);
                    continue;
                }
                switch (packet)
                {
                    case { Kind: 18, Payload: [2, ..] } when packet.Payload.Length is > 1 and <= 64:
                        {
                            RequestScreenKeyframe(Encoding.ASCII.GetString(packet.Payload, 1, packet.Payload.Length - 1));
                            continue;
                        }
                    case { Kind: 18, Payload: [3] }:
                        {
                            Interlocked.Exchange(ref _cameraKeyframeRequested, 1);
                            continue;
                        }
                    case { Kind: 17, Payload: [0 or 1] }:
                        {
                            var restored = packet.Payload[0] == 1;
                            if (restored)
                            {
                                RequestScreenKeyframe("iceRestored");
                                Interlocked.Exchange(ref _cameraKeyframeRequested, 1);
                                Interlocked.Exchange(ref _iceRecovery, null)?.TrySetResult();
                            }
                            else
                            {
                                if (_directRoute is null) Volatile.Write(ref _roomBitrateCutKbps, 0);
                                Interlocked.CompareExchange(ref _iceRecovery,
                                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
                            }
                            connectivityChanged(this, restored);
                            continue;
                        }
                }
                switch (packet.Kind)
                {
                    case RoomBitrateCutFrame:
                        {
                            ApplyRoomBitrateCut(packet.Payload);
                            continue;
                        }
                    case 16:
                        {
                            var report = JsonSerializer.Deserialize(packet.Payload, PionJsonContext.Default.PionStatistics);
                            if (report is not null)
                            {
                                report = await UpdateNetworkEstimateAsync(report, ct).ConfigureAwait(false);
                                UpdateDiagnostics(report);
                            }
                            continue;
                        }
                }
                if (packet.Kind == 2)
                {
                    var notice = JsonSerializer.Deserialize(packet.Payload, PionJsonContext.Default.PionNotification)
                                 ?? throw new InvalidDataException("Invalid Pion signaling notification.");
                    switch (notice)
                    {
                        case { Type: "roster", Tracks: { } tracks }:
                            _rosters.Writer.TryWrite(tracks);
                            break;
                        case { Type: "screen-preview-demand", ScreenPreviewId: { } id, Epoch: > 0 }:
                            if (_local.TryGetValue(MediaTrackSource.Screen, out var screen))
                                screen.RequestScreenPreview(id, notice.Epoch.Value);
                            break;
                        case { Type: "screen-preview-frame" }:
                            _screenPreviews.Receive(notice);
                            break;
                        case { Type: "screen-preview-part" }:
                            _screenPreviews.ReceivePart(packet.Payload);
                            break;
                        case { Type: "screen-keyframe", Source: "screen", Action: { } action, Reason: { } reason }:
                            ScreenKeyframeDiagnostics.Record(action, reason, notice.RtpTime, notice.PublisherSlot);
                            break;
                        case { Type: "video-demand", Source: "screen" or "camera", Enabled: { } enabled }:
                            {
                                var source = notice.Source == "screen" ? MediaTrackSource.Screen : MediaTrackSource.Camera;
                                var bit = 1 << SourceIndex(source);
                                if (enabled) Interlocked.Or(ref _requestedVideo, bit);
                                else Interlocked.And(ref _requestedVideo, ~bit);
                                if (_local.TryGetValue(source, out var publication)) publication.SetVideoDemand(enabled);
                                break;
                            }
                        case { Type: "publish" or "subscribe" or "error" }:
                            if (_directRoute is null && notice is { Type: "publish", Source: "screen", Enabled: false })
                            {
                                Volatile.Write(ref _screenTargetKbps, 0);
                                Volatile.Write(ref _roomBitrateCutKbps, 0);
                            }
                            Volatile.Read(ref _ack)?.TrySetResult(notice);
                            break;
                    }
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or JsonException
                                      or InvalidDataException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) failure = error;
        }
        finally
        {
            try
            {
                await CloseTransportAsync().ConfigureAwait(false);
            }
            finally
            {
                _rosters.Writer.TryComplete();
                _directNegotiation?.Description.Writer.TryComplete(failure);
                _directNegotiation?.Ready.Writer.TryComplete(failure);
            }
        }
    }

    private Task CloseTransportAsync() => _transportClose.ReportAsync(_lifetime, () => closed(this));

    /// <summary>Report the interruption before cancellation can complete any linked publication.</summary>
    internal sealed class TransportClose
    {
        private TaskCompletionSource? _notification;

        public async Task ReportAsync(CancellationTokenSource lifetime, Action notify)
        {
            if (lifetime.IsCancellationRequested) return;
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _notification, closing, null) is { } first)
            {
                // A concurrent unpublish must observe the interruption before reporting its own completion.
                await first.Task.ConfigureAwait(false);
                return;
            }
            try
            {
                notify();
            }
            finally
            {
                var cancellation = lifetime.CancelAsync();
                closing.TrySetResult();
                await cancellation.ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ControlAsync(PionControl command, CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _controls.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _iceRecovery) is { } recovery)
                await recovery.Task.WaitAsync(TimeSpan.FromSeconds(27), cancellation.Token).ConfigureAwait(false);
            var ack = new TaskCompletionSource<PionNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _ack, ack);
            await bridge.SendJsonAsync(2, command, PionJsonContext.Default.PionControl, cancellation.Token)
                .ConfigureAwait(false);
            PionNotification reply;
            try
            {
                try { reply = await ack.Task.WaitAsync(TimeSpan.FromSeconds(5), _lifetime.Token).ConfigureAwait(false); }
                catch (TimeoutException) when (Volatile.Read(ref _iceRecovery) is not null)
                {
                    reply = await ack.Task.WaitAsync(TimeSpan.FromSeconds(27), _lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                await CloseTransportAsync().ConfigureAwait(false);
                throw;
            }
            if (reply.Type == "error") return false;
            if (reply.Type != command.Type || reply.Source != command.Source || reply.Enabled != command.Enabled ||
                (command.Slot.HasValue && reply.Slot != command.Slot))
                throw new InvalidDataException("The server returned an unexpected Pion media acknowledgement.");
            return true;
        }
        catch (EndOfStreamException)
        {
            // A publisher may observe the closed bridge before the reader drains the final notifications.
            await CloseTransportAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            Volatile.Write(ref _ack, null);
            _controls.Release();
        }
    }

    private static string SourceName(MediaTrackSource source) => source switch
    {
        MediaTrackSource.Microphone => "microphone",
        MediaTrackSource.ScreenAudio => "screen-audio",
        MediaTrackSource.Screen => "screen",
        MediaTrackSource.Camera => "camera",
        _ => throw new NotSupportedException("Unsupported Pion media source.")
    };

    private static int SourceIndex(MediaTrackSource source) => source switch
    {
        MediaTrackSource.Microphone => 0,
        MediaTrackSource.ScreenAudio => 1,
        MediaTrackSource.Screen => 2,
        MediaTrackSource.Camera => 3,
        _ => throw new NotSupportedException("Unsupported Pion media source.")
    };
}
