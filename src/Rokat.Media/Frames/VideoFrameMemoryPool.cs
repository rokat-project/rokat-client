using System.Buffers;

namespace Rokat.Media.Frames;

/// <summary>Reuses frame-sized buffers with readable SIMD padding across media workers for one capture lifetime.</summary>
public sealed class VideoFrameMemoryPool : MemoryPool<byte>
{
    // libswscale SIMD may read this far beyond the last packed row.
    internal const int PlanePaddingBytes = 16;
    private readonly Lock _sync = new();
    private readonly byte[]?[] _buffers;
    private int _bufferLength;
    private int _count;
    private bool _disposed;

    public VideoFrameMemoryPool(int retainedBuffers = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retainedBuffers, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retainedBuffers, 2);
        _buffers = new byte[retainedBuffers][];
    }

    public override int MaxBufferSize => 7680 * 4320 * 4;

    public override IMemoryOwner<byte> Rent(int minimumBufferSize = -1)
    {
        if (minimumBufferSize == -1) minimumBufferSize = 4096;
        ArgumentOutOfRangeException.ThrowIfNegative(minimumBufferSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumBufferSize, MaxBufferSize);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_bufferLength != minimumBufferSize)
            {
                // A resize must not keep a cache for every size the window has visited.
                Array.Clear(_buffers);
                _count = 0;
                _bufferLength = minimumBufferSize;
            }

            byte[] pixels;
            if (_count == 0)
            {
                pixels = GC.AllocateUninitializedArray<byte>(minimumBufferSize + PlanePaddingBytes);
                pixels.AsSpan(minimumBufferSize).Clear();
            }
            else
            {
                pixels = _buffers[--_count]!;
                _buffers[_count] = null;
            }

            return new FrameMemory(this, pixels);
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (_sync)
        {
            _disposed = true;
            Array.Clear(_buffers);
            _count = 0;
        }
    }

    private void Return(byte[] pixels)
    {
        lock (_sync)
        {
            // Outstanding frame leases remain valid after capture stops. Their
            // final release drops the array instead of resurrecting this cache.
            if (!_disposed && pixels.Length == _bufferLength + PlanePaddingBytes && _count < _buffers.Length)
                _buffers[_count++] = pixels;
        }
    }

    /// <summary>Returns an array exactly once to its capture pool when the final frame lease releases it.</summary>
    private sealed class FrameMemory(VideoFrameMemoryPool pool, byte[] pixels) : IMemoryOwner<byte>
    {
        private byte[]? _pixels = pixels;

        public Memory<byte> Memory
        {
            get
            {
                var buffer = Volatile.Read(ref _pixels);
                ObjectDisposedException.ThrowIf(buffer is null, this);
                return buffer;
            }
        }

        public void Dispose()
        {
            var buffer = Interlocked.Exchange(ref _pixels, null);
            if (buffer is not null) pool.Return(buffer);
        }
    }
}
