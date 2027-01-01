using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

using Rokat.Media.Pion;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Owns one reliable ordered WebRTC DataChannel session for a direct file transfer.</summary>
public sealed partial class DirectMessageDataChannelSession : IAsyncDisposable, IDirectFileChannel
{
    public const int MaxFrameBytes = 64 * 1024;
    private const int MaxBufferedBytes = 128 * 1024;
    private const int MaxSignalingDescriptionBytes = 256 * 1024;
    private const int MaxCandidateBytes = 2048;
    private readonly long _peerId;
    private readonly ResolvedIceConfiguration _iceConfiguration;
    private readonly Channel<DirectMessageDataChannelEvent> _events = Channel.CreateBounded<DirectMessageDataChannelEvent>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    private readonly Channel<PooledMessage> _messages = Channel.CreateBounded<PooledMessage>(new BoundedChannelOptions(4)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = false,
        SingleWriter = false
    });
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TaskCompletionSource _bufferedAmountLow = NewSignal();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<long> _dataChannelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _selectedPairValidated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _remoteClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;
    private int _channelClosed;

    private DirectMessageDataChannelSession(long peerId, ResolvedIceConfiguration iceConfiguration)
    {
        _peerId = peerId;
        _iceConfiguration = iceConfiguration;
    }

    public IAsyncEnumerable<DirectMessageDataChannelEvent> Events(CancellationToken cancellationToken = default) =>
        _events.Reader.ReadAllAsync(cancellationToken);

    /// <remarks>The current frame memory remains valid until the enumeration advances to the next frame.</remarks>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadMessagesAsync(CancellationToken cancellationToken = default) =>
        ReadMessagesCoreAsync(cancellationToken);

    /// <summary>Creates the offerer's peer connection and starts a reliable ordered file channel.</summary>
    public static async Task<DirectMessageDataChannelSession> CreateOfferAsync(
        Uri? stunServer,
        IReadOnlyList<string>? turnUrls,
        string? turnUsername,
        string? turnCredential,
        int? turnRelayPortMin,
        int? turnRelayPortMax,
        CancellationToken cancellationToken = default, Uri? authenticatedOrigin = null)
    {
        var iceConfiguration = await ResolveIceConfigurationAsync(stunServer, turnUrls, turnUsername, turnCredential,
            turnRelayPortMin, turnRelayPortMax, cancellationToken, authenticatedOrigin).ConfigureAwait(false);
        var session = await CreateSessionAsync(iceConfiguration, acceptRemoteChannel: false)
            .ConfigureAwait(false);
        try
        {
            session.StartOffer();
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Creates the answerer's peer connection and applies a validated remote offer.</summary>
    public static async Task<DirectMessageDataChannelSession> CreateAnswerAsync(
        Uri? stunServer,
        IReadOnlyList<string>? turnUrls,
        string? turnUsername,
        string? turnCredential,
        int? turnRelayPortMin,
        int? turnRelayPortMax,
        string remoteOfferSdp,
        CancellationToken cancellationToken = default, Uri? authenticatedOrigin = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteOfferSdp);
        var iceConfiguration = await ResolveIceConfigurationAsync(stunServer, turnUrls, turnUsername, turnCredential,
            turnRelayPortMin, turnRelayPortMax, cancellationToken, authenticatedOrigin).ConfigureAwait(false);
        var session = await CreateSessionAsync(iceConfiguration, acceptRemoteChannel: true)
            .ConfigureAwait(false);
        try
        {
            session.SetRemoteDescription(remoteOfferSdp, "offer");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Applies a remote SDP description after removing all candidates outside the selected network policy.</summary>
    public void SetRemoteDescription(string sdp, string type)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sdp);
        if (Encoding.UTF8.GetByteCount(sdp) > MaxSignalingDescriptionBytes)
            throw new InvalidDataException("The remote ICE description is too large.");
        if (type is not ("offer" or "answer")) throw new ArgumentOutOfRangeException(nameof(type));
        var safeSdp = FilterSdpCandidates(sdp);
        var result = SetFileRemoteDescription(_peerId, type, safeSdp);
        if (result != 0) throw NativeFailure("Could not apply the remote direct-file description", result);
    }

    /// <summary>Adds a remote ICE candidate permitted by the selected network policy.</summary>
    public void AddRemoteCandidate(string candidate, string? mid)
    {
        ThrowIfDisposed();
        if (Encoding.UTF8.GetByteCount(candidate) > MaxCandidateBytes)
            throw new InvalidDataException("The remote ICE candidate is too large.");
        if (!IsAllowedDirectCandidate(candidate)) return;
        var result = AddFileCandidate(_peerId, candidate, mid);
        if (result != 0) throw NativeFailure("Could not add the remote direct-file ICE candidate", result);
    }

    /// <summary>Sends one bounded binary frame, waiting while the native DataChannel buffer is above its limit.</summary>
    public async Task SendMessageAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        switch (message.Length)
        {
            case > MaxFrameBytes:
                throw new ArgumentOutOfRangeException(nameof(message));
            case 0:
                throw new ArgumentException("A direct-file frame cannot be empty.", nameof(message));
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var operationToken = linkedCancellation.Token;
        await _sendLock.WaitAsync(operationToken).ConfigureAwait(false);
        try
        {
            var channelId = await WaitForDataChannelAsync(operationToken).ConfigureAwait(false);
            while (true)
            {
                var bufferedLow = Volatile.Read(ref _bufferedAmountLow).Task;
                operationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _channelClosed) != 0)
                    throw new IOException("The direct-file data channel closed while sending.");
                if (!HasPublicSelectedPair())
                    throw new IOException("The direct-file ICE route is no longer permitted.");
                var buffered = GetFileBufferedAmount(_peerId);
                if (buffered < 0) throw NativeFailure("Could not read the direct-file channel buffer", buffered);
                if (buffered + message.Length <= MaxBufferedBytes) break;
                await bufferedLow.WaitAsync(operationToken).ConfigureAwait(false);
            }

            var result = SendMessagePinned(channelId, message);
            if (result != 0) throw NativeFailure("Could not send a direct-file frame", result);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Waits briefly for the peer to close after consuming the final authenticated transfer receipt.</summary>
    public async Task WaitForRemoteCloseAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await _remoteClosed.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            // The final receipt has already been sent. A peer that stays open only delays local cleanup.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync();
        _dataChannelReady.TrySetCanceled(_lifetime.Token);
        _selectedPairValidated.TrySetCanceled(_lifetime.Token);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseNativePeer();
            await Task.WhenAll(_eventWorker ?? Task.CompletedTask, _messageWorker ?? Task.CompletedTask).ConfigureAwait(false);
            _events.Writer.TryComplete();
            _messages.Writer.TryComplete();
            while (_messages.Reader.TryRead(out var message)) ReturnMessage(message);
        }
        finally
        {
            _sendLock.Release();
            _sendLock.Dispose();
            _lifetime.Dispose();
        }
    }

    internal static async Task<ResolvedIceConfiguration> ResolveIceConfigurationAsync(Uri? stunServer,
        IReadOnlyList<string>? turnUrls, string? turnUsername, string? turnCredential, int? turnRelayPortMin,
        int? turnRelayPortMax, CancellationToken cancellationToken, Uri? authenticatedOrigin = null)
    {
        var policy = LanMediaPolicy.FromOrigin(authenticatedOrigin);
        var validRelayPortRange = DirectMessageIceCandidatePolicy.IsValidTurnRelayRange(
            turnRelayPortMin, turnRelayPortMax);
        if (stunServer is null && (turnUrls is null || turnUrls.Count == 0))
            throw new ArgumentException("At least one STUN or authenticated TURN server is required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var stunResolution = ResolveHostAsync(IsValidStunUri(stunServer, policy) ? stunServer!.IdnHost : null, deadline.Token);
        var turnResolutions = new List<(Uri Uri, Task<IPAddress[]> Resolution)>();
        if (validRelayPortRange && turnUrls is { Count: > 0 and <= 8 } &&
            DirectMessageIceCandidatePolicy.IsUsableTurnCredential(turnUsername, turnCredential))
        {
            foreach (var url in turnUrls)
            {
                // The direct-file protocol uses TURN over UDP.
                if (ParseTurnUdpUri(url, policy) is { } uri)
                    turnResolutions.Add((uri, ResolveHostAsync(uri.IdnHost, deadline.Token)));
            }
        }

        await Task.WhenAll(turnResolutions.Select(endpoint => endpoint.Resolution)
            .Append(stunResolution)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var stunAddresses = await stunResolution.ConfigureAwait(false);
        if (stunAddresses.Length == 0 || !stunAddresses.All(policy.AllowsEndpointAddress))
            stunAddresses = [];
        var turnEndpoints = turnResolutions.Select(endpoint => (endpoint.Uri, Addresses: endpoint.Resolution.Result))
            .Where(endpoint => endpoint.Addresses.Length > 0 && endpoint.Addresses.All(policy.AllowsEndpointAddress)).ToArray();

        var relayAddresses = new HashSet<IPAddress>();
        var nativeUrls = new List<string>(1 + turnEndpoints.Length);
        if (stunServer is not null && stunAddresses.Length > 0)
        {
            var address = DirectMessageIceCandidatePolicy.NormalizeAddress(stunAddresses[0]);
            nativeUrls.Add(new UriBuilder("stun", address.ToString(), stunServer.Port).Uri.AbsoluteUri);
        }
        foreach (var (uri, addresses) in turnEndpoints)
        {
            var normalized = addresses.Select(DirectMessageIceCandidatePolicy.NormalizeAddress).ToArray();
            relayAddresses.UnionWith(normalized);
            var address = normalized.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork) ?? normalized[0];
            nativeUrls.Add(DirectMessageIceCandidatePolicy.BuildAuthenticatedTurnUri(uri, address, turnUsername!, turnCredential!));
        }
        if (nativeUrls.Count == 0)
            throw new InvalidOperationException("No configured STUN or TURN/UDP endpoint is available within the network policy.");
        var turnEnabled = relayAddresses.Count > 0;
        return new ResolvedIceConfiguration(nativeUrls, relayAddresses, turnEnabled,
            turnEnabled ? turnRelayPortMin : null, turnEnabled ? turnRelayPortMax : null, policy);
    }

    private static async Task<IPAddress[]> ResolveHostAsync(string? host, CancellationToken token)
    {
        if (host is null) return [];
        if (IPAddress.TryParse(host, out var address)) return [address];
        try { return await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false); }
        catch (ArgumentException) { return []; }
        catch (SocketException) { return []; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return []; }
    }

    private static bool IsValidStunUri(Uri? uri, LanMediaPolicy policy) =>
        uri is { IsAbsoluteUri: true, Scheme: "stun", Query.Length: 0 } && HasIceEndpoint(uri, policy);

    private static Uri? ParseTurnUdpUri(string value, LanMediaPolicy policy) => value is { Length: <= 2048 } &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri is { Scheme: "turn", Query: "?transport=udp" } &&
        HasIceEndpoint(uri, policy) ? uri : null;

    private static bool HasIceEndpoint(Uri uri, LanMediaPolicy policy) => policy.AllowsEndpoint(uri) &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath is "" or "/" && uri.Port is > 0 and <= 65535;

    internal sealed record ResolvedIceConfiguration(IReadOnlyList<string> ServerUris,
        IReadOnlySet<IPAddress> RelayAddresses, bool TurnEnabled, int? RelayPortMin, int? RelayPortMax, LanMediaPolicy? Policy = null);

    private string FilterSdpCandidates(string sdp)
    {
        var output = new StringBuilder(sdp.Length);
        using var reader = new StringReader(sdp);
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase) ||
                IsAllowedDirectCandidate(line[2..]))
            {
                output.Append(line).Append("\r\n");
            }
        }

        if (Encoding.UTF8.GetByteCount(output.ToString()) > MaxSignalingDescriptionBytes)
            throw new InvalidDataException("The ICE description is too large.");
        return output.Length == 0
            ? throw new InvalidDataException("The remote SDP contained no usable direct-file data.")
            : output.ToString();
    }

    private bool IsAllowedLocalCandidate(string candidate)
        => DirectMessageIceCandidatePolicy.IsAllowedLocalCandidate(candidate, _iceConfiguration.TurnEnabled,
            _iceConfiguration.RelayAddresses, _iceConfiguration.RelayPortMin, _iceConfiguration.RelayPortMax, _iceConfiguration.Policy);

    private bool IsAllowedDirectCandidate(string candidate)
        => DirectMessageIceCandidatePolicy.IsAllowedCandidate(candidate,
            _iceConfiguration.TurnEnabled, _iceConfiguration.RelayAddresses, _iceConfiguration.RelayPortMin,
            _iceConfiguration.RelayPortMax, _iceConfiguration.Policy);

    private void HandleNativeError(int nativeId, string error)
    {
        Volatile.Write(ref _channelClosed, 1);
        _remoteClosed.TrySetResult();
        WakeBufferedAmountWaiters();
        PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.Error, nativeId, error));
        _dataChannelReady.TrySetException(new IOException(error));
        _selectedPairValidated.TrySetException(new IOException(error));
        _messages.Writer.TryComplete(new IOException(error));
    }

    private void PublishEvent(DirectMessageDataChannelEvent value)
    {
        if (_events.Writer.TryWrite(value)) return;
        FailSession(new IOException("The direct-file signaling event queue exceeded its limit."));
    }

    private void FailSession(Exception exception)
    {
        Volatile.Write(ref _channelClosed, 1);
        _remoteClosed.TrySetResult();
        WakeBufferedAmountWaiters();
        _dataChannelReady.TrySetException(exception);
        _selectedPairValidated.TrySetException(exception);
        _messages.Writer.TryComplete(exception);
        _events.Writer.TryComplete(exception);
    }

    private async Task<long> WaitForDataChannelAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var channelId = await _dataChannelReady.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _selectedPairValidated.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return channelId;
    }

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadMessagesCoreAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _messages.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (!HasPublicSelectedPair())
                        throw new IOException("The direct-file ICE route is no longer permitted.");
                    yield return message.Buffer.AsMemory(0, message.Length);
                }
                finally
                {
                    ReturnMessage(message);
                }
            }
        }
        finally
        {
            while (_messages.Reader.TryRead(out var message)) ReturnMessage(message);
        }
    }

    private static void ReturnMessage(PooledMessage message)
    {
        CryptographicOperations.ZeroMemory(message.Buffer);
        ArrayPool<byte>.Shared.Return(message.Buffer);
    }

    private bool HasPublicSelectedPair()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _selectedPairAllowed) == 0) return false;
        Span<byte> buffer = stackalloc byte[4096];
        unsafe
        {
            fixed (byte* pointer = buffer)
            {
                var length = GetFileSelectedPair(_peerId, pointer, buffer.Length);
                if (length <= 0 || length > buffer.Length) return false;
                try
                {
                    var reader = new System.Text.Json.Utf8JsonReader(buffer[..length]);
                    using var document = System.Text.Json.JsonDocument.ParseValue(ref reader);
                    var pair = document.RootElement;
                    return IsAllowedLocalCandidate(pair.GetProperty("local").GetString() ?? string.Empty) &&
                           IsAllowedDirectCandidate(pair.GetProperty("remote").GetString() ?? string.Empty);
                }
                catch (System.Text.Json.JsonException)
                {
                    return false;
                }
            }
        }
    }

    private void WakeBufferedAmountWaiters()
    {
        var previous = Interlocked.Exchange(ref _bufferedAmountLow, NewSignal());
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private static InvalidOperationException NativeFailure(string operation, int errorCode) =>
        new($"{operation} failed with native error {errorCode}.");

    private readonly record struct PooledMessage(byte[] Buffer, int Length);

    private static unsafe int SendMessagePinned(long channelId, ReadOnlyMemory<byte> payload)
    {
        using var handle = payload.Pin();
        return SendFileMessage(channelId, (byte*)handle.Pointer, payload.Length);
    }
}

public enum DirectMessageDataChannelEventKind
{
    LocalDescription,
    LocalCandidate,
    DataChannelCreated,
    DataChannelReady,
    DataChannelClosed,
    PeerState,
    Error,
    SelectedCandidatePair
}

public sealed record DirectMessageDataChannelEvent(
    DirectMessageDataChannelEventKind Kind,
    int Value,
    string? First = null,
    string? Second = null);
