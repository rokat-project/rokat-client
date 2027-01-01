using System.Buffers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Files;

/// <summary>Adapts authorized HTTP range reads to LibVLC's synchronous seekable input with a bounded memory cache.</summary>
public sealed class FilePlaybackStream : Stream
{
    public const int MaximumRangeBytes = 512 * 1024;
    private readonly Func<long, Memory<byte>, CancellationToken, Task<int>> _read;
    private readonly CancellationTokenSource _lifetime;
    private readonly Lock _gate = new();
    private byte[]? _cache;
    private int _cacheLength;
    private long _cacheOffset;
    private RangeRead? _next;
    private Task _retiring = Task.CompletedTask;
    private long _position;
    private int _disposed;

    public FilePlaybackStream(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read,
        params CancellationToken[] cancellationTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        Length = length;
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _lifetime = cancellationTokens.Length == 0
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationTokens);
    }

    public override bool CanRead => _disposed == 0;
    public override bool CanSeek => _disposed == 0;
    public override bool CanWrite => false;
    public override long Length { get; }

    public override long Position
    {
        get
        {
            lock (_gate)
            {
                return _position;
            }
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _lifetime.Token.ThrowIfCancellationRequested();
            if (buffer.Length == 0 || _position == Length) return 0;
            if (_cacheLength == 0 || _position < _cacheOffset || _position >= _cacheOffset + _cacheLength)
            {
                var count = (int)Math.Min(MaximumRangeBytes, Length - _position);
                // A failed refill may have overwritten part of the old range. It
                // must never become readable again after a seek back into it.
                _cacheLength = 0;
                if (_next is { } next && next.Offset == _position)
                {
                    _next = null;
                    if (_cache is not null) ArrayPool<byte>.Shared.Return(_cache);
                    _cache = null;
                    try
                    {
                        _cache = next.Result.GetAwaiter().GetResult();
                    }
                    catch (Exception error) when (!_lifetime.IsCancellationRequested &&
                        error is IOException or TimeoutException or OperationCanceledException or
                            HttpRequestException { StatusCode: null } or
                            AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } or
                            AppApiException { StatusCode: >= 500 and <= 599 })
                    {
                        // A speculative read may have timed out during a long pause. Recheck on demand.
                        _cache = ArrayPool<byte>.Shared.Rent(count);
                        ReadRangeAsync(_position, _cache, count, _lifetime.Token).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        next.Cancellation.Dispose();
                    }
                }
                else
                {
                    CancelNext();
                    if (_cache is not null && _cache.Length < count)
                    {
                        ArrayPool<byte>.Shared.Return(_cache);
                        _cache = null;
                    }
                    _cache ??= ArrayPool<byte>.Shared.Rent(count);
                    ReadRangeAsync(_position, _cache, count, _lifetime.Token).GetAwaiter().GetResult();
                }
                _lifetime.Token.ThrowIfCancellationRequested();
                _cacheLength = count;
                _cacheOffset = _position;
                var nextOffset = _cacheOffset + count;
                if (nextOffset < Length) StartNext(nextOffset);
            }

            var index = (int)(_position - _cacheOffset);
            var copied = Math.Min(buffer.Length, _cacheLength - index);
            _cache.AsSpan(index, copied).CopyTo(buffer);
            _position += copied;
            return copied;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _lifetime.Token.ThrowIfCancellationRequested();
            var position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (position < 0 || position > Length) throw new IOException("The seek is outside the original file.");
            if (_next is { } next && position != _position &&
                !(position >= _cacheOffset && position < _cacheOffset + _cacheLength) &&
                position != next.Offset)
                CancelNext();
            return _position = position;
        }
    }

    private async Task ReadRangeAsync(long offset, byte[] buffer, int count, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var received = await _read(offset, buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (received != count) throw new InvalidDataException("The video range is incomplete.");
    }

    private void StartNext(long offset)
    {
        CancelNext();
        // A transport may finish cancellation slowly. Never accumulate abandoned buffers.
        if (!_retiring.IsCompleted) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _next = new RangeRead(offset, cancellation, FetchAsync(cancellation.Token));
        return;

        async Task<byte[]> FetchAsync(CancellationToken token)
        {
            var count = (int)Math.Min(MaximumRangeBytes, Length - offset);
            var buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                await ReadRangeAsync(offset, buffer, count, token).ConfigureAwait(false);
                return buffer;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }
    }

    private void CancelNext()
    {
        if (_next is not { } next) return;
        _next = null;
        next.Cancellation.Cancel();
        _retiring = ReleaseAsync(next);

        static async Task ReleaseAsync(RangeRead read)
        {
            try
            {
                var buffer = await read.Result.ConfigureAwait(false);
                ArrayPool<byte>.Shared.Return(buffer);
            }
            catch (Exception)
            {
                // An abandoned read may fail or be cancelled.
            }
            finally
            {
                read.Cancellation.Dispose();
            }
        }
    }

    private sealed record RangeRead(long Offset, CancellationTokenSource Cancellation, Task<byte[]> Result);

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            // Cancel before acquiring the read lock so an in-flight HTTP read can finish.
            try
            {
                _lifetime.Cancel();
            }
            finally
            {
                lock (_gate)
                {
                    CancelNext();
                    var cache = _cache;
                    _cache = null;
                    _cacheLength = 0;
                    if (cache is not null) ArrayPool<byte>.Shared.Return(cache);
                    _lifetime.Dispose();
                }
            }

        base.Dispose(disposing);
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}
