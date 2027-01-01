namespace Rokat.Client.Core.Files;

/// <summary>Counts an authorized streamed response without owning its destination so incomplete originals are rejected before saving.</summary>
public sealed class FileReadCounterStream(Stream destination) : Stream
{
    private readonly Stream _destination = destination ?? throw new ArgumentNullException(nameof(destination));
    public long WrittenBytes { get; private set; }
    public IProgress<long>? Progress { get; init; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => _destination.CanWrite;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => WrittenBytes;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _destination.Write(buffer, offset, count);
        WrittenBytes += count;
        Progress?.Report(WrittenBytes);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _destination.Write(buffer);
        WrittenBytes += buffer.Length;
        Progress?.Report(WrittenBytes);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        await _destination.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        WrittenBytes += buffer.Length;
        Progress?.Report(WrittenBytes);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override void Flush()
    {
        _destination.Flush();
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return _destination.FlushAsync(cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count)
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
}
