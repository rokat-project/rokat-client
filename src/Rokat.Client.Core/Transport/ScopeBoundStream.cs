namespace Rokat.Client.Core.Transport;

/// <summary>Closes the proven transport stream when its local authority is retired, even after a WebSocket upgrade.</summary>
internal sealed class ScopeBoundStream : Stream
{
    private readonly Stream _inner;
    private readonly CancellationToken _lifetime;
    private readonly CancellationTokenRegistration _registration;
    private readonly TaskCompletionSource _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closed;

    public ScopeBoundStream(Stream inner, CancellationToken lifetime)
    {
        _inner = inner;
        _lifetime = lifetime;
        _registration = lifetime.UnsafeRegister(static state => ((ScopeBoundStream)state!).Revoke(), this);
    }

    private void Revoke() => _ = CloseInnerAsync();

    private async Task CloseInnerAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            await _closedSignal.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            // Never wait for a registration that may be executing this exact callback.
            _registration.Unregister();
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Retiring an already-broken transport has the same closed outcome.
        }
        finally { _closedSignal.TrySetResult(); }
    }

    private bool IsClosed => Volatile.Read(ref _closed) != 0 || _lifetime.IsCancellationRequested;
    private Stream Open
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            return _inner;
        }
    }

    public override bool CanRead => !IsClosed && _inner.CanRead;
    public override bool CanWrite => !IsClosed && _inner.CanWrite;
    public override bool CanSeek => !IsClosed && _inner.CanSeek;
    public override bool CanTimeout => !IsClosed && _inner.CanTimeout;
    public override int ReadTimeout { get => Open.ReadTimeout; set => Open.ReadTimeout = value; }
    public override int WriteTimeout { get => Open.WriteTimeout; set => Open.WriteTimeout = value; }
    public override long Length => Open.Length;
    public override long Position { get => Open.Position; set => Open.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => Open.Seek(offset, origin);
    public override void SetLength(long value) => Open.SetLength(value);
    public override void Flush() => Open.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => Open.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => Open.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => Open.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Open.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Open.ReadAsync(buffer, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => Open.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => Open.Write(buffer);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Open.WriteAsync(buffer, offset, count, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        Open.WriteAsync(buffer, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing) CloseInnerAsync().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await CloseInnerAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
