using Avalonia;
using Avalonia.Media.Imaging;

namespace Rokat.Desktop.Services.Images;

/// <summary>Shares a decoded image between the cache, cards and viewer until its last reference is released.</summary>
public sealed class ImagePreview(
    Bitmap image,
    Action? released = null,
    AnimatedImageSource? animation = null,
    Action? idle = null,
    PixelSize? sourceSize = null) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Bitmap _image = image;
    private readonly PixelSize _sourceSize = sourceSize ?? image.PixelSize;
    private readonly AnimatedImageSource? _animation = animation;
    private int _references = 1;
    private bool _disposed;

    internal bool HasLeases
    {
        get
        {
            lock (_gate)
            {
                return _references > (_disposed ? 0 : 1);
            }
        }
    }

    public Lease Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _references++;
            return new Lease(this);
        }
    }

    private Lease AcquireFromLease()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_references == 0, this);
            _references++;
            return new Lease(this);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Release();
    }

    private void Release()
    {
        bool fullyReleased, isIdle;
        lock (_gate)
        {
            fullyReleased = --_references == 0;
            isIdle = _references == 1 && !_disposed;
        }

        if (fullyReleased)
            try
            {
                _image.Dispose();
            }
            finally
            {
                released?.Invoke();
            }
        else if (isIdle) idle?.Invoke();
    }

    /// <summary>Releases one consumer reference without invalidating other displays of the image.</summary>
    public sealed class Lease : IDisposable
    {
        private ImagePreview? _owner;
        public Bitmap Image { get; }
        public PixelSize SourceSize { get; }
        public AnimatedImageSource? Animation { get; }
        public bool WasResident { get; internal set; }
        public Func<CancellationToken, Task<Lease?>>? Refresh { get; internal set; }

        internal Lease(ImagePreview owner)
        {
            _owner = owner;
            Image = owner._image;
            SourceSize = owner._sourceSize;
            Animation = owner._animation;
        }

        internal void FenceRefresh(Func<CancellationToken, Task> validate, CancellationToken lifetime,
            CancellationToken access)
        {
            if (Refresh is not { } refresh) return;
            Refresh = async cancellationToken =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime, access);
                await validate(linked.Token).ConfigureAwait(false);
                var updated = await refresh(linked.Token).ConfigureAwait(false);
                try
                {
                    await validate(linked.Token).ConfigureAwait(false);
                    return updated;
                }
                catch
                {
                    updated?.Dispose();
                    throw;
                }
            };
        }

        public Lease Acquire()
        {
            return _owner?.AcquireFromLease() ?? throw new ObjectDisposedException(nameof(Lease));
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release();
        }
    }
}
