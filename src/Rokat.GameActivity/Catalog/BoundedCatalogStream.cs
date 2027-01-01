namespace Rokat.GameActivity.Catalog;

/// <summary>Caps the decompressed size of the embedded game catalog, leaving ownership of the source to the caller.</summary>
internal sealed class BoundedCatalogStream(Stream source, long limit) : Stream
{
    private long _remaining = limit;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Account(source.Read(buffer, offset, (int)Math.Min(count, _remaining + 1)));
    }

    public override async ValueTask<int>
        ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return Account(await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining + 1)], cancellationToken)
            .ConfigureAwait(false));
    }

    private int Account(int read)
    {
        _remaining -= read;
        return _remaining < 0 ? throw new InvalidDataException("Game catalog exceeds the decoded size limit.") : read;
    }

    public override void Flush()
    {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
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
