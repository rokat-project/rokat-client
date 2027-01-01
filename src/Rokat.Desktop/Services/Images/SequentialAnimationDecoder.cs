using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Reuses the latest persistent animation canvas while keeping RestorePrevious frames in separate scratch pixels.</summary>
internal sealed class SequentialAnimationDecoder(SKCodec codec, SKImageInfo info, bool allowIncompleteInput = false,
    SKCodecFrameInfo[]? frameInfo = null) : IDisposable
{
    public SKCodecFrameInfo[] FrameInfo { get; } = frameInfo ?? codec.FrameInfo;
    private readonly int _frameCount = Math.Max(1, codec.FrameCount);
    private readonly SKBitmap _canvas = new(info);
    private SKBitmap? _temporary;
    private int _priorFrame = -1;
    private int _nextFrame;
    private bool _disposed;

    /// <summary>Returns borrowed pixels, valid only until the next decode or disposal; retained frames must copy them.</summary>
    public SKBitmap DecodeFrame(int index, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (index < 0 || index >= _frameCount) throw new ArgumentOutOfRangeException(nameof(index));
        if (index == 0)
        {
            _priorFrame = -1;
            _nextFrame = 0;
        }

        if (index != _nextFrame) throw new InvalidOperationException("Animation frames must be decoded in order.");

        var metadata = index < FrameInfo.Length ? FrameInfo[index] : default;
        var restorePrevious = metadata.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious;
        var target = restorePrevious ? _temporary ??= new SKBitmap(info) : _canvas;
        // Skia permits any non-RestorePrevious prior in [RequiredFrame, index).
        // It applies background disposal and transparent blending itself. A transient
        // frame must never replace the persistent canvas used by subsequent frames.
        var prior = metadata.RequiredFrame >= 0 && _priorFrame >= metadata.RequiredFrame ? _priorFrame : -1;
        if (restorePrevious && prior >= 0 && !_canvas.CopyTo(target))
            throw new InvalidDataException("The animation frame buffer cannot be copied.");
        var result = codec.GetPixels(info, target.GetPixels(), target.RowBytes, new SKCodecOptions(index, prior));
        if (result != SKCodecResult.Success && !(allowIncompleteInput && result == SKCodecResult.IncompleteInput))
            throw new InvalidDataException($"The animation frame could not be decoded: {result}.");
        // A partial decode remains displayable for profile media, but cannot be
        // advertised as a fully decoded prior frame for the next native call.
        if (result == SKCodecResult.IncompleteInput) _priorFrame = -1;
        else if (!restorePrevious) _priorFrame = index;
        _nextFrame = index + 1;
        token.ThrowIfCancellationRequested();
        return target;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _temporary?.Dispose();
        }
        finally
        {
            _canvas.Dispose();
        }
    }
}
