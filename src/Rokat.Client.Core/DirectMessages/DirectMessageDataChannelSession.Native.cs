using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rokat.Client.Core.DirectMessages;

public sealed partial class DirectMessageDataChannelSession
{
    private const string PionLibrary = "rokat_pion_client";
    // The bridge forwards pion/webrtc ICEConnectionState values in its state events.
    private const int IceConnected = 3;
    private const int IceCompleted = 4;
    private const int IceFailed = 6;
    private Task? _eventWorker;
    private Task? _messageWorker;
    private int _selectedPairAllowed;
    private int _dataChannelIsOpen;

    static DirectMessageDataChannelSession()
    {
        NativeLibrary.SetDllImportResolver(typeof(DirectMessageDataChannelSession).Assembly,
            static (name, _, _) =>
            {
                if (!string.Equals(name, PionLibrary, StringComparison.Ordinal)) return 0;
                var configuredBridge = Environment.GetEnvironmentVariable("ROKAT_SFU_CLIENT_BRIDGE");
                if (!string.IsNullOrWhiteSpace(configuredBridge))
                {
                    if (!Path.IsPathFullyQualified(configuredBridge) || !File.Exists(configuredBridge))
                        throw new InvalidOperationException("Configure the Pion client bridge with an existing absolute path.");
                    return NativeLibrary.Load(configuredBridge);
                }
                var fileName = OperatingSystem.IsWindows() ? "rokat_pion_client.dll" :
                    OperatingSystem.IsLinux() ? "librokat_pion_client.so" : "librokat_pion_client.dylib";
                var packagedBridge = Path.Combine(AppContext.BaseDirectory, "libs", "pion", fileName);
                if (File.Exists(packagedBridge)) return NativeLibrary.Load(packagedBridge);

                var mediaDirectory = Path.Combine(AppContext.BaseDirectory, "pion", fileName);
                return NativeLibrary.Load(File.Exists(mediaDirectory)
                    ? mediaDirectory
                    : Path.Combine(AppContext.BaseDirectory, fileName));
            });
    }

    private static async Task<DirectMessageDataChannelSession> CreateSessionAsync(
        ResolvedIceConfiguration iceConfiguration, bool acceptRemoteChannel)
    {
        var peer = CreateNativePeer(iceConfiguration.ServerUris, acceptRemoteChannel, iceConfiguration.Policy?.ServerHost);
        if (peer <= 0) throw NativeFailure("Could not create the Pion direct-file peer", peer < int.MinValue ? int.MinValue : (int)peer);
        var session = new DirectMessageDataChannelSession(peer, iceConfiguration);
        session._eventWorker = Task.Factory.StartNew(session.EventWorker, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        session._messageWorker = Task.Factory.StartNew(session.MessageWorker, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.Yield();
        return session;
    }

    private static long CreateNativePeer(IReadOnlyList<string> serverUris, bool acceptRemoteChannel, string? lanServerHost)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (lanServerHost is not null) writer.WriteString("lanServerHost", lanServerHost);
            writer.WriteStartArray("iceServers");
            foreach (var value in serverUris)
            {
                var uri = new Uri(value);
                writer.WriteStartObject();
                writer.WriteStartArray("urls");
                var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
                var url = $"{uri.Scheme}:{host}:{uri.Port}{uri.Query}";
                writer.WriteStringValue(url);
                writer.WriteEndArray();
                if (uri is { Scheme: "turn", UserInfo.Length: > 0 })
                {
                    var separator = uri.UserInfo.IndexOf(':');
                    if (separator <= 0) throw new InvalidDataException("Invalid authenticated TURN URL.");
                    writer.WriteString("username", Uri.UnescapeDataString(uri.UserInfo[..separator]));
                    writer.WriteString("credential", Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]));
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(stream.ToArray());
        return CreateFilePeer(json, acceptRemoteChannel ? 1 : 0);
    }

    private void StartOffer()
    {
        var result = StartFileOffer(_peerId);
        if (result != 0) throw NativeFailure("Could not create Pion direct-file offer", result);
    }

    private void CloseNativePeer()
    {
        _ = CloseFilePeer(_peerId);
    }

    private unsafe void EventWorker()
    {
        var buffer = new byte[MaxSignalingDescriptionBytes + 1024];
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                int length;
                fixed (byte* pointer = buffer)
                    length = NextFileEvent(_peerId, pointer, buffer.Length, 100);
                if (length == 0) continue;
                if (length < 0) break;
                using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
                var root = document.RootElement;
                var kind = root.GetProperty("kind").GetString();
                var value = root.TryGetProperty("value", out var eventValue) ? eventValue.GetInt32() : 0;
                switch (kind)
                {
                    case "description":
                        var sdp = root.GetProperty("sdp").GetString();
                        var type = root.GetProperty("type").GetString();
                        if (sdp is not null && type is not null &&
                            Encoding.UTF8.GetByteCount(sdp) <= MaxSignalingDescriptionBytes)
                            PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.LocalDescription, value,
                                FilterSdpCandidates(sdp), type));
                        else FailSession(new InvalidDataException("The Pion local ICE description is invalid."));
                        break;
                    case "candidate":
                        var candidate = root.GetProperty("candidate").GetString();
                        var mid = root.TryGetProperty("mid", out var midValue) ? midValue.GetString() : null;
                        if (candidate is not null && Encoding.UTF8.GetByteCount(candidate) <= MaxCandidateBytes &&
                            IsAllowedDirectCandidate(candidate))
                            PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.LocalCandidate, value, candidate, mid));
                        break;
                    case "ready":
                        Volatile.Write(ref _dataChannelIsOpen, 1);
                        if (Volatile.Read(ref _selectedPairAllowed) != 0)
                        {
                            PublishDataChannelReady();
                        }
                        break;
                    case "created":
                        PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.DataChannelCreated, checked((int)_peerId)));
                        break;
                    case "buffered": WakeBufferedAmountWaiters(); break;
                    case "closed":
                        Volatile.Write(ref _channelClosed, 1);
                        _remoteClosed.TrySetResult();
                        WakeBufferedAmountWaiters();
                        PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.DataChannelClosed, checked((int)_peerId)));
                        break;
                    case "pair":
                        var local = root.GetProperty("local").GetString();
                        var remote = root.GetProperty("remote").GetString();
                        if (local is not null && remote is not null &&
                            IsAllowedLocalCandidate(local) && IsAllowedDirectCandidate(remote))
                        {
                            Volatile.Write(ref _selectedPairAllowed, 1);
                            _selectedPairValidated.TrySetResult();
                            if (Volatile.Read(ref _dataChannelIsOpen) != 0)
                                PublishDataChannelReady();
                            PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.SelectedCandidatePair, value, local, remote));
                        }
                        else
                        {
                            Volatile.Write(ref _selectedPairAllowed, 0);
                            FailSession(new IOException("The selected Pion ICE route is disallowed."));
                        }
                        break;
                    case "state":
                        if (value is not (IceConnected or IceCompleted)) Volatile.Write(ref _selectedPairAllowed, 0);
                        PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.PeerState, value));
                        // ICE can fail without a DataChannel close while the sender is waiting for the receipt.
                        if (value == IceFailed)
                        {
                            FailSession(new IOException("The direct-file ICE connection failed."));
                            return;
                        }
                        break;
                    case "error":
                        var error = root.GetProperty("error").GetString() ?? "Pion DataChannel failed.";
                        HandleNativeError(value, error);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (!_lifetime.IsCancellationRequested)
        {
            FailSession(error);
        }
    }

    private void PublishDataChannelReady()
    {
        if (!_dataChannelReady.TrySetResult(_peerId)) return;
        PublishEvent(new DirectMessageDataChannelEvent(DirectMessageDataChannelEventKind.DataChannelReady, checked((int)_peerId)));
    }

    private unsafe void MessageWorker()
    {
        var buffer = new byte[MaxFrameBytes];
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                int length;
                fixed (byte* pointer = buffer)
                    length = ReceiveFileMessage(_peerId, pointer, buffer.Length, 100);
                if (length == 0) continue;
                if (length < 0)
                {
                    _messages.Writer.TryComplete();
                    break;
                }
                var message = ArrayPool<byte>.Shared.Rent(length);
                buffer.AsSpan(0, length).CopyTo(message);
                var pooled = new PooledMessage(message, length);
                try { _messages.Writer.WriteAsync(pooled, _lifetime.Token).AsTask().GetAwaiter().GetResult(); }
                catch { ReturnMessage(pooled); throw; }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (!_lifetime.IsCancellationRequested)
        {
            _messages.Writer.TryComplete(error);
        }
        finally
        {
            _messages.Writer.TryComplete();
        }
    }

    [LibraryImport(PionLibrary, EntryPoint = "pion_file_create", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static unsafe partial long CreateFilePeer(string configuration, int acceptRemoteChannel);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_offer")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int StartFileOffer(long handle);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_set_remote_description", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SetFileRemoteDescription(long handle, string type, string description);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_candidate", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AddFileCandidate(long handle, string candidate, string? mid);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_next_event")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static unsafe partial int NextFileEvent(long handle, byte* buffer, int capacity, int timeoutMs);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_send")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static unsafe partial int SendFileMessage(long handle, byte* data, int length);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_receive")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static unsafe partial int ReceiveFileMessage(long handle, byte* buffer, int capacity, int timeoutMs);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_selected_pair")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static unsafe partial int GetFileSelectedPair(long handle, byte* buffer, int capacity);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_buffered")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GetFileBufferedAmount(long handle);
    [LibraryImport(PionLibrary, EntryPoint = "pion_file_close")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CloseFilePeer(long handle);
}
