using System.Text;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Connection;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Pion.Transport;

namespace Rokat.Media.Pion;

/// <summary>Connects Rokat's media coordinators to the SFU or a private peer.</summary>
public sealed class PionMediaSession : IMediaVideoSession, IMediaRemoteTrackEvents, IMediaAudioTransmitPermitSession,
    IMediaDiagnostics, IMediaScreenEncoderCapabilities, IMediaRoomPreparation
{
    private readonly string _bridgePath;
    private readonly PionOpus _opus;
    private readonly PionVideoCodec _video;
    private readonly SemaphoreSlim _transitions = new(1);
    private PionConnection? _connection;
    private int _state;
    private int _disposed;
    private long _catalogRevision;

    private PionMediaSession(string bridgePath, string opusPath, string videoLibrary)
    {
        _bridgePath = bridgePath;
        _opus = PionOpus.Load(opusPath);
        _video = new PionVideoCodec(videoLibrary);
    }

    public static PionMediaSession Create(string portableDirectory) =>
        TryCreate(portableDirectory) ??
        throw new InvalidOperationException("The Rokat SFU components are missing from the client installation.");

    public static PionMediaSession? TryCreate(string? portableDirectory = null)
    {
        var bridge = Environment.GetEnvironmentVariable("ROKAT_SFU_CLIENT_BRIDGE");
        var opus = Environment.GetEnvironmentVariable("ROKAT_SFU_OPUS_DLL");
        var videoLibrary = Environment.GetEnvironmentVariable("ROKAT_SFU_VIDEO_CODEC");
        if (!Directory.Exists(portableDirectory)) portableDirectory = null;
        if (portableDirectory is not null)
        {
            if (string.IsNullOrEmpty(bridge))
            {
                var bridgeFile = OperatingSystem.IsWindows()
                    ? "rokat_pion_client.dll"
                    : OperatingSystem.IsLinux()
                        ? "librokat_pion_client.so"
                        : throw new PlatformNotSupportedException("The Pion client bridge is not available on this platform.");
                bridge = Path.Combine(portableDirectory, bridgeFile);
            }
            opus ??= Path.Combine(portableDirectory, "libopus-0.dll");
        }
        else if (string.IsNullOrEmpty(bridge))
        {
            return null;
        }

        var bridgePath = RequireMediaFile(bridge, "Pion bridge");
        var videoFile = OperatingSystem.IsWindows() ? "rokat_video.dll" : "librokat_video.so";
        videoLibrary ??= Path.Combine(portableDirectory ?? Path.GetDirectoryName(bridgePath)!, videoFile);
        return new PionMediaSession(bridgePath, RequireMediaFile(opus, "libopus"),
            RequireMediaFile(videoLibrary, "Rokat video codec"));
    }

    private static string RequireMediaFile(string? path, string component) =>
        path is not null && Path.IsPathFullyQualified(path) && File.Exists(path)
            ? path
            : throw new InvalidOperationException($"Configure {component} with an existing absolute path.");

    public MediaConnectionState State => (MediaConnectionState)Volatile.Read(ref _state);
    public MediaVideoTarget? SelectedVideoTarget => Volatile.Read(ref _connection)?.SelectedVideoTarget;
    public bool IsPublicationActive(IMediaPublication publication) =>
        Volatile.Read(ref _connection)?.IsPublicationActive(publication) == true;
    public event EventHandler<MediaConnectionStateChangedEventArgs>? StateChanged;
    public event EventHandler<MediaDisconnectedEventArgs>? Disconnected;
    public event EventHandler<MediaTrackSubscribedEventArgs>? TrackSubscribed;
    public event EventHandler<MediaTrackUnsubscribedEventArgs>? TrackUnsubscribed;
    public event EventHandler<MediaRemoteTracksChangedEventArgs>? RemoteTracksChanged;
    public event EventHandler? Reconnecting;
    public event EventHandler? Reconnected;

    public async Task ConnectAsync(Uri mediaServer, string roomToken, Guid instanceId, string identityKey,
        Uri authenticatedOrigin, CancellationToken cancellationToken = default)
    {
        var room = ValidateRoom(mediaServer, roomToken, instanceId, identityKey, authenticatedOrigin);
        await ConnectCoreAsync(room, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Negotiates a separate room without starting media workers or changing this session.</summary>
    public async Task<IPreparedMediaRoom> PrepareRoomAsync(Uri mediaServer, string roomToken, Guid instanceId,
        string identityKey, Uri authenticatedOrigin, CancellationToken cancellationToken)
    {
        var room = ValidateRoom(mediaServer, roomToken, instanceId, identityKey, authenticatedOrigin);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = CreateConnection();
        try
        {
            await NegotiateRoomAsync(connection, room, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new PreparedRoom(this, connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static (Uri Server, string Token, Guid InstanceId, string IdentityKey, LanMediaPolicy Policy)
        ValidateRoom(Uri mediaServer, string roomToken, Guid instanceId, string identityKey, Uri authenticatedOrigin)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOrigin);
        var policy = LanMediaPolicy.FromOrigin(authenticatedOrigin);
        ValidateMediaServer(mediaServer, policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(roomToken);
        if (instanceId == Guid.Empty || string.IsNullOrWhiteSpace(identityKey))
            throw new ArgumentException("A trusted server identity is required.", nameof(identityKey));
        return (mediaServer, roomToken, instanceId, identityKey, policy);
    }

    private static void ValidateMediaServer(Uri mediaServer, LanMediaPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(mediaServer);
        if (!mediaServer.IsAbsoluteUri || mediaServer.Scheme is not ("ws" or "wss") ||
            !policy.AllowsEndpoint(mediaServer) ||
            mediaServer.AbsolutePath != "/" || mediaServer.UserInfo.Length != 0 ||
            mediaServer.Query.Length != 0 || mediaServer.Fragment.Length != 0)
            throw new ArgumentException("Invalid media server origin.", nameof(mediaServer));
    }

    public async Task ConnectDirectAsync(PionDirectCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        await ConnectCoreAsync(null, call, cancellationToken).ConfigureAwait(false);
    }

    private async Task ConnectCoreAsync((Uri Server, string Token, Guid InstanceId, string IdentityKey, LanMediaPolicy Policy)? room, PionDirectCall? directCall,
        CancellationToken cancellationToken)
    {
        await _transitions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await DisconnectCoreAsync().ConfigureAwait(false);
            ChangeState(MediaConnectionState.Connecting);
            PionConnection? connection = null;
            try
            {
                connection = CreateConnection();
                if (room is { } sfu)
                    await NegotiateRoomAsync(connection, sfu, cancellationToken).ConfigureAwait(false);
                else
                    await connection.NegotiateDirectAsync(directCall!, cancellationToken).ConfigureAwait(false);

                StartConnection(connection);
            }
            catch
            {
                Volatile.Write(ref _connection, null);
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                ChangeState(MediaConnectionState.Disconnected);
                throw;
            }
        }
        finally
        {
            _transitions.Release();
        }
    }

    private static async Task NegotiateRoomAsync(PionConnection connection,
        (Uri Server, string Token, Guid InstanceId, string IdentityKey, LanMediaPolicy Policy) room,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (!await room.Policy.AllowsEndpointAsync(room.Server, timeout.Token).ConfigureAwait(false))
                throw new ArgumentException("The media server hostname must resolve to supported addresses.", nameof(room));

            var address = new UriBuilder(room.Server) { Host = room.Server.IdnHost, Path = "/sfu/rtc" }.Uri;
            await connection.NegotiateAsync(address, room.Token, room.InstanceId, room.IdentityKey,
                room.Policy.ServerHost, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested &&
                                                      !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Voice room negotiation timed out.", error);
        }
    }

    private PionConnection CreateConnection()
    {
        PionConnection? connection = null;
        connection = new PionConnection(new PionBridge(_bridgePath), _opus, _video,
            sub => TrackSubscribed?.Invoke(this, new MediaTrackSubscribedEventArgs(sub.Track, sub)),
            sub => TrackUnsubscribed?.Invoke(this, new MediaTrackUnsubscribedEventArgs(sub.Track, sub)),
            (_, tracks) =>
            {
                // Each new transport starts numbering its own catalog at one.
                var next = Interlocked.Increment(ref _catalogRevision);
                if (!ReferenceEquals(Volatile.Read(ref _connection), connection)) return;
                RemoteTracksChanged?.Invoke(this, new MediaRemoteTracksChangedEventArgs(next, tracks));
            },
            OnConnectivityChanged,
            OnTransportClosed);
        return connection;
    }

    private void StartConnection(PionConnection connection)
    {
        Volatile.Write(ref _connection, connection);
        ChangeState(MediaConnectionState.Connected);
        connection.Start();
    }

    private async Task ActivatePreparedAsync(PionConnection connection, CancellationToken cancellationToken)
    {
        await _transitions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _connection) is not null || State != MediaConnectionState.Disconnected)
                throw new InvalidOperationException("The current media session must be closed before activation.");

            try
            {
                StartConnection(connection);
            }
            catch
            {
                Volatile.Write(ref _connection, null);
                ChangeState(MediaConnectionState.Disconnected);
                throw;
            }
        }
        finally
        {
            _transitions.Release();
        }
    }

    /// <summary>Owns a separate negotiated connection until activation transfers ownership.</summary>
    private sealed class PreparedRoom(PionMediaSession owner, PionConnection connection) : IPreparedMediaRoom
    {
        private PionConnection? _connection = connection;

        public async Task ActivateAsync(CancellationToken cancellationToken)
        {
            var pending = Interlocked.Exchange(ref _connection, null) ??
                throw new InvalidOperationException("The prepared room has already been consumed.");
            try
            {
                await owner.ActivatePreparedAsync(pending, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await pending.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            var pending = Interlocked.Exchange(ref _connection, null);
            if (pending is not null) await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _transitions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _transitions.Release(); }
    }

    public Task<IMediaPublication> PublishAudioAsync(MediaTrackSource source, string trackName, MediaAudioFormat format,
        IAsyncEnumerable<AudioFrame> frames, CancellationToken cancellationToken = default) =>
        RequireConnection().PublishAudioAsync(source, trackName, format, frames, null, cancellationToken);

    public Task<IMediaPublication> PublishAudioWithTransmitPermitAsync(MediaTrackSource source, string trackName,
        MediaAudioFormat format, IAsyncEnumerable<AudioFrame> frames, Func<MediaAudioTransmitPermit> transmitPermit,
        CancellationToken cancellationToken = default) =>
        RequireConnection().PublishAudioAsync(source, trackName, format, frames, transmitPermit, cancellationToken);

    public Task<IMediaPublication> PublishVideoAsync(MediaTrackSource source, string trackName, MediaVideoFormat format,
        IAsyncEnumerable<VideoFrame> frames, CancellationToken cancellationToken = default) =>
        RequireConnection().PublishVideoAsync(source, trackName, format, frames, cancellationToken);

    public Task<ScreenEncoderCapabilities> GetScreenEncoderCapabilitiesAsync() => _video.GetScreenEncoderCapabilitiesAsync();

    /// <summary>Checks the native video library and its ABI without creating a hardware encoder.</summary>
    public void ValidateVideoRuntime() => _video.ValidateRuntime();

    public IReadOnlyList<IMediaSubscription> GetActiveSubscriptions() =>
        Volatile.Read(ref _connection)?.Subscriptions ?? [];

    public Task<MediaTransportDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref _connection)?.Diagnostics ?? PionTelemetry.Empty());
    }

    /// <summary>Starts a transport restart while keeping the currently admitted room and publications.</summary>
    public Task RequestIceRestartAsync(CancellationToken cancellationToken = default) =>
        RequireConnection().RequestIceRestartAsync(cancellationToken);

    /// <summary>Gathers a fresh direct-call ICE offer or an answer to a remote restart offer.</summary>
    public async Task<string> CreateDirectIceDescriptionAsync(IReadOnlyList<PionDirectIceServer> iceServers,
        string? remoteOffer, CancellationToken cancellationToken)
    {
        var reply = await RequireDirectConnection().ExchangeDirectRestartAsync(
            new PionDirectRestart(remoteOffer is null ? "offer" : "answer", remoteOffer, iceServers), cancellationToken)
            .ConfigureAwait(false);
        return reply.Length <= 1
            ? throw new InvalidDataException("Pion did not provide the direct-call ICE description.")
            : Encoding.UTF8.GetString(reply);
    }

    /// <summary>Applies the peer's answer to a pending direct-call ICE restart.</summary>
    public async Task ApplyDirectIceAnswerAsync(string answer, CancellationToken cancellationToken)
    {
        var reply = await RequireDirectConnection().ExchangeDirectRestartAsync(
            new PionDirectRestart("apply", answer, null), cancellationToken).ConfigureAwait(false);
        if (reply is not [1]) throw new InvalidDataException("Pion did not acknowledge the direct-call ICE answer.");
    }

    public Task<IReadOnlyList<MediaRemoteTrack>> GetRemoteTracksAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MediaRemoteTrack>>(Volatile.Read(ref _connection)?.Tracks ?? []);
    }

    public Task SetVideoReceptionEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _connection)?.SetVideoEnabledAsync(enabled, cancellationToken) ?? Task.CompletedTask;

    public Task SelectVideoAsync(MediaVideoTarget? target, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _connection)?.SelectVideoAsync(target, cancellationToken) ?? Task.CompletedTask;

    public Task SetThumbnailTrackAsync(string? trackId, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _connection)?.SetThumbnailAsync(trackId, cancellationToken) ?? Task.CompletedTask;

    public Task<VideoFrame?> GetScreenPreviewAsync(MediaRemoteTrack track, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _connection)?.GetScreenPreviewAsync(track, cancellationToken) ?? Task.FromResult<VideoFrame?>(null);

    public Task SetVideoDisplaySizeAsync(MediaVideoDisplaySize? size, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (size is { Width: < 1 or > 7680 } or { Height: < 1 or > 4320 })
            throw new ArgumentOutOfRangeException(nameof(size), "The display size must be within supported video bounds.");
        return Volatile.Read(ref _connection)?.SetVideoDisplaySizeAsync(size, cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>Gates media while the direct call waits for authorization on its new route.</summary>
    public Task SetDirectMediaPausedAsync(bool paused, CancellationToken cancellationToken) =>
        RequireDirectConnection().SetDirectMediaPausedAsync(paused, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        await DisconnectAsync().ConfigureAwait(false);
    }

    private PionConnection RequireConnection() => State == MediaConnectionState.Connected &&
                                                  Volatile.Read(ref _connection) is { } current
        ? current
        : throw new InvalidOperationException("The Pion media session is disconnected.");

    private PionConnection RequireDirectConnection() =>
        State is MediaConnectionState.Connected or MediaConnectionState.Reconnecting &&
        Volatile.Read(ref _connection) is { } current
            ? current
            : throw new InvalidOperationException("The Pion direct call is disconnected.");

    private async Task DisconnectCoreAsync()
    {
        var old = Interlocked.Exchange(ref _connection, null);
        if (old is null) return;
        try { await old.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (ChangeState(MediaConnectionState.Disconnected))
                Disconnected?.Invoke(this, new MediaDisconnectedEventArgs(MediaDisconnectReason.ClientInitiated));
        }
    }

    private void OnTransportClosed(PionConnection connection)
    {
        if (ReferenceEquals(Volatile.Read(ref _connection), connection) && ChangeState(MediaConnectionState.Disconnected))
            Disconnected?.Invoke(this, new MediaDisconnectedEventArgs(MediaDisconnectReason.SignalClose));
    }

    private void OnConnectivityChanged(PionConnection connection, bool restored)
    {
        if (!ReferenceEquals(Volatile.Read(ref _connection), connection)) return;
        if (restored)
        {
            if (ChangeState(MediaConnectionState.Connected, MediaConnectionState.Reconnecting))
                Reconnected?.Invoke(this, EventArgs.Empty);
        }
        else if (ChangeState(MediaConnectionState.Reconnecting, MediaConnectionState.Connected))
        {
            Reconnecting?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool ChangeState(MediaConnectionState value, MediaConnectionState? expected = null)
    {
        // A late ICE notification must not revive a transport already closed by the control or roster worker.
        if (expected is { } from)
        {
            if (Interlocked.CompareExchange(ref _state, (int)value, (int)from) != (int)from) return false;
        }
        else if (Interlocked.Exchange(ref _state, (int)value) == (int)value) return false;

        StateChanged?.Invoke(this, new MediaConnectionStateChangedEventArgs(value));
        return true;
    }
}
