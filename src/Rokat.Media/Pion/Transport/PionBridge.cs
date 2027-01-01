using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Diagnostics;

namespace Rokat.Media.Pion.Transport;

/// <summary>Distinguishes a closed bridge from an end of stream reported by a capture device.</summary>
internal sealed class PionBridgeClosedException() : EndOfStreamException("The Pion bridge session is closed.");

/// <summary>Exchanges signaling and encoded media with the native Pion client bridge.</summary>
internal sealed class PionBridge : IAsyncDisposable
{
    private const int MaxMessage = 8 * 1024 * 1024;
    private const int MaxPayload = MaxMessage - 1;
    private const int ReceiveQueueCapacity = 8;
    private const int ReceiveBufferSize = 64 * 1024;
    private static readonly TimeSpan QueueRetryDelay = TimeSpan.FromMilliseconds(1);

    private readonly NativeBridge _native;
    private readonly long _handle;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly SemaphoreSlim _audioWrites = new(1, 1);
    private bool _direct;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<PionMessage> _received = Channel.CreateBounded<PionMessage>(new BoundedChannelOptions(ReceiveQueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        // Shutdown can drain pending video leases while the connection reader is exiting.
        SingleReader = false,
        SingleWriter = true,
        AllowSynchronousContinuations = false
    });
    private readonly byte[] _writeVideoHeader = new byte[23];
    private const byte ScreenFrameDequeued = 33;
    private int _frameSequence;
    private PendingFrameAck? _pendingFrameAck;
    private readonly Task _receiveWorker;
    private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public PionBridge(string path)
    {
        _native = NativeBridge.Load(path);
        _handle = _native.Create();
        if (_handle <= 0) throw new IOException("The native Pion bridge could not create a client session.");
        _receiveWorker = Task.Factory.StartNew(ReceiveWorker, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public Task SendJsonAsync<T>(byte kind, T message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken cancellationToken) =>
        SendAsync(kind, JsonSerializer.SerializeToUtf8Bytes(message, type), cancellationToken);

    public async Task<bool> SendAsync(byte kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken,
        Func<bool>? permit = null)
    {
        if (payload.Length >= MaxMessage) throw new InvalidDataException("Pion bridge frame exceeds its limit.");
        ThrowIfDisposed();
        // Audio has no shared video header and must not wait behind video or control retries.
        var writes = kind is 3 or 4 && !Volatile.Read(ref _direct) ? _audioWrites : _writes;
        await writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (kind == 11) Volatile.Write(ref _direct, true);
            return await SendWhenAcceptedAsync(kind, ReadOnlyMemory<byte>.Empty, payload, cancellationToken, permit)
                .ConfigureAwait(false);
        }
        finally
        {
            writes.Release();
        }
    }

    public Task SendCameraFrameAsync(PionScalableFrame frame, int framesPerSecond,
        CancellationToken cancellationToken) =>
        WriteVideoFrameAsync(frame, framesPerSecond, cancellationToken);

    public async Task<PionScreenBridgeSendTiming> SendScreenFrameAsync(PionScalableFrame frame, int fps,
        int bitrateKbps, CancellationToken cancellationToken)
    {
        // Once the pacer takes this frame, encoding can overlap its RTP send. The next frame
        // waits for its own dequeue credit, so only one dependent frame can queue behind it.
        var id = unchecked((uint)Interlocked.Increment(ref _frameSequence));
        if (id == 0) id = unchecked((uint)Interlocked.Increment(ref _frameSequence));
        var pending = new PendingFrameAck(id);
        Volatile.Write(ref _pendingFrameAck, pending);
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            await WriteVideoFrameAsync(frame, fps, cancellationToken, bitrateKbps, id)
                .ConfigureAwait(false);
            var written = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!await pending.Dequeued.WaitAsync(cancellationToken).ConfigureAwait(false))
                throw new PionBridgeClosedException();
            var acknowledged = System.Diagnostics.Stopwatch.GetTimestamp();
            return new PionScreenBridgeSendTiming(written - started, acknowledged - written);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingFrameAck, null, pending);
        }
    }

    private async Task WriteVideoFrameAsync(PionScalableFrame frame, int framesPerSecond,
        CancellationToken cancellationToken, int screenBitrateKbps = 0, uint? screenFrameId = null)
    {
        var kind = screenFrameId.HasValue ? (byte)5 : (byte)7;
        var headerLength = screenFrameId.HasValue ? 23 : 9;
        if (frame.Length > MaxMessage - headerLength - 1)
            throw new InvalidDataException("Pion bridge video frame exceeds its limit.");
        ThrowIfDisposed();
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteUInt16BigEndian(_writeVideoHeader, checked((ushort)frame.Width));
            BinaryPrimitives.WriteUInt16BigEndian(_writeVideoHeader.AsSpan(2), checked((ushort)frame.Height));
            BinaryPrimitives.WriteUInt16BigEndian(_writeVideoHeader.AsSpan(4), checked((ushort)framesPerSecond));
            if (screenFrameId is { } id)
            {
                _writeVideoHeader[6] = (byte)((frame.Flags & 1) | 4);
                BinaryPrimitives.WriteUInt32BigEndian(_writeVideoHeader.AsSpan(7), checked((uint)screenBitrateKbps));
                BinaryPrimitives.WriteUInt32BigEndian(_writeVideoHeader.AsSpan(11), frame.EncodeMicroseconds);
                BinaryPrimitives.WriteUInt32BigEndian(_writeVideoHeader.AsSpan(15), frame.CaptureRtpTime);
                BinaryPrimitives.WriteUInt32BigEndian(_writeVideoHeader.AsSpan(19), id);
            }
            else
            {
                _writeVideoHeader[6] = frame.Spatial;
                _writeVideoHeader[7] = frame.Temporal;
                _writeVideoHeader[8] = frame.Flags;
            }
            await SendWhenAcceptedAsync(kind, _writeVideoHeader.AsMemory(0, headerLength), default, cancellationToken,
                    video: frame)
                .ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async ValueTask<PionMessage> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _received.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException error) when (error.InnerException is IOException ioException)
        {
            throw ioException;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _ = DisposeCoreAsync();
        return new ValueTask(_disposeCompleted.Task);
    }

    private async Task<bool> SendWhenAcceptedAsync(byte kind, ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken, Func<bool>? permit = null,
        PionScalableFrame? video = null)
    {
        while (true)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (permit is not null && !permit()) return false;
            var result = video is { } packet
                ? _native.SendVideo(_handle, kind, prefix.Span, packet)
                : _native.Send(_handle, kind, prefix, payload);
            switch (result)
            {
                case 0:
                    return true;
                case 1:
                    {
                        await Task.Delay(QueueRetryDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                case -1:
                    throw new PionBridgeClosedException();
            }
            throw new IOException(result == -2
                ? "The native Pion bridge rejected an invalid message."
                : $"The native Pion bridge returned unexpected send status {result}.");
        }
    }

    private void ReceiveWorker()
    {
        var pool = ArrayPool<byte>.Create(ReceiveBufferSize, maxArraysPerBucket: 4);
        var buffer = pool.Rent(ReceiveBufferSize);
        var kind = new byte[1];
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var result = _native.Receive(_handle, kind, buffer, timeoutMs: 100);
                if (result == 0) continue;
                if (result == -1) break;
                if (result == -2) throw new IOException("The native Pion bridge rejected a receive request.");
                var payloadLength = result - 1;
                if (payloadLength is < 0 or > MaxPayload)
                    throw new InvalidDataException("The native Pion bridge returned an oversized frame.");
                if (kind[0] == ScreenFrameDequeued && payloadLength == sizeof(uint))
                {
                    Volatile.Read(ref _pendingFrameAck)?.Acknowledge(BinaryPrimitives.ReadUInt32BigEndian(buffer));
                    continue;
                }
                PionMessage message;
                if (payloadLength > buffer.Length)
                {
                    // The native bridge supplies the kind only on a successful copy.
                    var payload = GC.AllocateUninitializedArray<byte>(payloadLength);
                    if (_native.Receive(_handle, kind, payload, timeoutMs: 0) != result)
                        throw new IOException("The native Pion bridge could not return the pending frame.");
                    message = new PionMessage(kind[0], payload);
                }
                else if (kind[0] is 5 or 6)
                    message = TakeVideoPacket(kind[0], ref buffer, payloadLength, pool);
                else
                    message = new PionMessage(kind[0], [.. buffer.AsSpan(0, payloadLength)]);
                try
                {
                    _received.Writer.WriteAsync(message, _lifetime.Token).AsTask().GetAwaiter().GetResult();
                }
                catch
                {
                    message.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            _received.Writer.TryComplete(error is IOException ? error : new IOException("The Pion bridge receive worker failed.", error));
            return;
        }
        finally
        {
            pool.Return(buffer);
            Volatile.Read(ref _pendingFrameAck)?.Close();
        }
        _received.Writer.TryComplete(new PionBridgeClosedException());
    }

    internal static PionMessage TakeVideoPacket(byte kind, ref byte[] buffer, int length, ArrayPool<byte> pool)
    {
        // Hand off large frames directly. A small frame should not pin a full receive buffer in each queue slot.
        if (length >= ReceiveBufferSize / 4)
        {
            var message = new PionMessage(kind, buffer, length, pool);
            buffer = pool.Rent(ReceiveBufferSize);
            return message;
        }

        var small = pool.Rent(length);
        buffer.AsSpan(0, length).CopyTo(small);
        return new PionMessage(kind, small, length, pool);
    }

    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync();
        try
        {
            await _writes.WaitAsync().ConfigureAwait(false);
            try
            {
                await _audioWrites.WaitAsync().ConfigureAwait(false);
                try
                {
                    await Task.Run(() => _native.Close(_handle)).ConfigureAwait(false);
                }
                finally
                {
                    _audioWrites.Release();
                }
            }
            finally
            {
                _writes.Release();
            }
        }
        catch (Exception error)
        {
            _received.Writer.TryComplete(error);
        }
        try
        {
            await _receiveWorker.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _received.Writer.TryComplete(error);
        }
        finally
        {
            _received.Writer.TryComplete();
            while (_received.Reader.TryRead(out var pending)) pending.Dispose();
            _lifetime.Dispose();
            _disposeCompleted.TrySetResult();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Completes once when the matching screen frame is dequeued or the bridge closes.</summary>
    internal sealed class PendingFrameAck(uint id)
    {
        private readonly TaskCompletionSource<bool> _dequeued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> Dequeued => _dequeued.Task;

        public void Acknowledge(uint frameId)
        {
            if (frameId == id) _dequeued.TrySetResult(true);
        }

        public void Close() => _dequeued.TrySetResult(false);
    }

    /// <summary>Loads and binds the process-wide C ABI library without unloading the Go runtime.</summary>
    private sealed unsafe class NativeBridge
    {
        private static readonly Lock LoadLock = new();
        private static NativeBridge? _instance;
        private readonly string _path;
        private readonly delegate* unmanaged[Cdecl]<long> _create;
        private readonly delegate* unmanaged[Cdecl]<long, byte, byte*, int, byte*, int, int> _send;
        private readonly delegate* unmanaged[Cdecl]<long, byte*, byte*, int, int, int> _receive;
        private readonly delegate* unmanaged[Cdecl]<long, int> _close;

        private NativeBridge(string path)
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Pion bridge path must be absolute.", nameof(path));
            _path = Path.GetFullPath(path);
            var library = NativeLibrary.Load(_path);
            _create = (delegate* unmanaged[Cdecl]<long>)NativeLibrary.GetExport(library, "pion_client_create");
            _send = (delegate* unmanaged[Cdecl]<long, byte, byte*, int, byte*, int, int>)NativeLibrary.GetExport(library, "pion_client_send");
            _receive = (delegate* unmanaged[Cdecl]<long, byte*, byte*, int, int, int>)NativeLibrary.GetExport(library, "pion_client_receive");
            _close = (delegate* unmanaged[Cdecl]<long, int>)NativeLibrary.GetExport(library, "pion_client_close");
        }

        public static NativeBridge Load(string path)
        {
            lock (LoadLock)
            {
                var native = _instance ??= new NativeBridge(path);
                var fullPath = Path.GetFullPath(path);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return !string.Equals(native._path, fullPath, comparison)
                    ? throw new InvalidOperationException("A different Pion client bridge library is already loaded in this process.")
                    : native;
            }
        }

        public long Create() => _create();

        public int Send(long handle, byte kind, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> payload)
        {
            using var prefixPin = prefix.Pin();
            using var payloadPin = payload.Pin();
            return _send(handle, kind, (byte*)prefixPin.Pointer, prefix.Length,
                (byte*)payloadPin.Pointer, payload.Length);
        }

        public int Receive(long handle, byte[] kind, byte[] buffer, int timeoutMs)
        {
            fixed (byte* kindPointer = kind)
            fixed (byte* bufferPointer = buffer)
                return _receive(handle, kindPointer, bufferPointer, buffer.Length, timeoutMs);
        }

        public int SendVideo(long handle, byte kind, ReadOnlySpan<byte> prefix, PionScalableFrame packet)
        {
            // The publication awaits all retries before advancing or disposing the native encoder.
            // A successful Go send copies the bytes into the bridge-owned queue.
            fixed (byte* header = prefix)
                return _send(handle, kind, header, prefix.Length, (byte*)packet.Address, packet.Length);
        }

        public int Close(long handle) => _close(handle);
    }
}
