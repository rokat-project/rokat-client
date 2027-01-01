using Rokat.Client.Core.Transport;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

public enum ServerEmojiImageFailure
{
    FileSize,
    Dimensions,
    Format,
    Animation,
    Invalid,
    Complexity,
    Busy
}

/// <summary>Identifies a recoverable local image selection failure without exposing decoder details.</summary>
public sealed class ServerEmojiImageException(ServerEmojiImageFailure reason) : Exception
{
    public ServerEmojiImageFailure Reason { get; } = reason;
}

public sealed record ServerEmojiImageSelection(string FileName, ProfileAvatarContent Content, int Width, int Height);

/// <summary>Reads and validates an emoji before upload while preserving its original bytes and animation.</summary>
public static class ServerEmojiImageProcessor
{
    private const int MaximumBytes = ServerEmojiLimits.MaximumUploadBytes;
    private const int MaximumDimension = ServerEmojiLimits.MaximumDimension;
    private static readonly SemaphoreSlim ValidationSlots = new(2, 2);
    private static readonly SemaphoreSlim HeavyValidationSlot = new(1, 1);

    public static Task<ServerEmojiImageSelection> ReadAsync(string path, CancellationToken token)
    {
        return Task.Run(
            async () =>
            {
                await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    16384, true);
                if (source.Length is < 1 or > MaximumBytes)
                    throw new ServerEmojiImageException(ServerEmojiImageFailure.FileSize);
                byte[] bytes;
                try
                {
                    bytes = await ImageContentReader.ReadAsync(source, MaximumBytes, token).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    throw new ServerEmojiImageException(ServerEmojiImageFailure.FileSize);
                }

                // The bounded structural scan can classify expensive GIFs without occupying
                // a native decoder slot. Only one heavy validation competes with smaller images.
                var gif = Preflight(bytes, token);
                var heavy = gif is { } scan && scan.WorkUnits >= ServerEmojiLimits.GifHeavyWorkThreshold;
                var heavyHeld = false;
                var slotHeld = false;
                try
                {
                    using (var queue = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        queue.CancelAfter(ServerEmojiLimits.GifQueueTimeout);
                        try
                        {
                            if (heavy)
                            {
                                await HeavyValidationSlot.WaitAsync(queue.Token).ConfigureAwait(false);
                                heavyHeld = true;
                            }
                            await ValidationSlots.WaitAsync(queue.Token).ConfigureAwait(false);
                            slotHeld = true;
                            queue.Token.ThrowIfCancellationRequested();
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                                                                  queue.IsCancellationRequested)
                        {
                            throw new ServerEmojiImageException(ServerEmojiImageFailure.Busy);
                        }
                    }

                    // A cooperative deadline bounds the sequence of native calls, not an individual
                    // in-progress Skia call. Keep the slot until the native work has actually returned.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(ServerEmojiLimits.GifProcessingTimeout);
                    try
                    {
                        var processing = deadline.Token;
                        processing.ThrowIfCancellationRequested();
                        using var data = SKData.CreateCopy(bytes);
                        using var codec = SKCodec.Create(data);
                        processing.ThrowIfCancellationRequested();
                        if (codec is null) throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
                        var type = InspectCodec(codec, gif, processing, out var gifFrames);
                        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888,
                            SKAlphaType.Premul);
                        var frames = gifFrames ?? codec.FrameInfo;
                        processing.ThrowIfCancellationRequested();
                        using var decoder = new SequentialAnimationDecoder(codec, info, frameInfo: frames);
                        var count = Math.Max(1, codec.FrameCount);
                        for (var index = 0; index < count; index++)
                            decoder.DecodeFrame(index, processing);
                        processing.ThrowIfCancellationRequested();
                        return new ServerEmojiImageSelection(Path.GetFileName(path),
                            new ProfileAvatarContent(type, bytes), codec.Info.Width, codec.Info.Height);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
                    {
                        throw new ServerEmojiImageException(ServerEmojiImageFailure.Complexity);
                    }
                    catch (Exception error) when (error is InvalidDataException or ServerEmojiImageException)
                    {
                        token.ThrowIfCancellationRequested();
                        if (deadline.IsCancellationRequested)
                            throw new ServerEmojiImageException(ServerEmojiImageFailure.Complexity);
                        if (error is ServerEmojiImageException) throw;
                        throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
                    }
                }
                finally
                {
                    if (slotHeld) ValidationSlots.Release();
                    if (heavyHeld) HeavyValidationSlot.Release();
                }
            }, token);
    }

    /// <summary>Checks the encoded upload and GIF work estimate before creating a native codec.</summary>
    internal static ServerEmojiGifInspection? Preflight(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 1 or > MaximumBytes)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.FileSize);
        if (!ServerEmojiGifBudget.IsGif(bytes)) return null;

        var inspection = ServerEmojiGifBudget.Inspect(bytes, token);
        if (inspection.Failure == ServerEmojiGifFailure.None) return inspection;
        throw new ServerEmojiImageException(inspection.Failure switch
        {
            ServerEmojiGifFailure.FileSize => ServerEmojiImageFailure.FileSize,
            ServerEmojiGifFailure.Dimensions => ServerEmojiImageFailure.Dimensions,
            ServerEmojiGifFailure.Complexity => ServerEmojiImageFailure.Complexity,
            _ => ServerEmojiImageFailure.Invalid
        });
    }

    /// <summary>Checks format and native metadata against the bounded GIF scan and the declared content type.</summary>
    internal static string InspectCodec(SKCodec codec, ServerEmojiGifInspection? gif, CancellationToken token,
        out SKCodecFrameInfo[]? gifFrames, string? declaredType = null, bool verifyFrames = true)
    {
        gifFrames = null;
        token.ThrowIfCancellationRequested();
        if (codec.Info.Width is < 1 or > MaximumDimension || codec.Info.Height is < 1 or > MaximumDimension)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Dimensions);
        var type = ImageContentReader.ServerContentType(codec.EncodedFormat);
        if (type is null || codec.EncodedFormat == SKEncodedImageFormat.Jpeg)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Format);
        if (declaredType is not null && declaredType != type)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
        var count = codec.FrameCount;
        token.ThrowIfCancellationRequested();
        if (type == "image/gif")
        {
            if (gif is not { } scan || scan.Width != codec.Info.Width || scan.Height != codec.Info.Height ||
                scan.FrameCount != Math.Max(1, count))
                throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
            if (verifyFrames)
            {
                gifFrames = codec.FrameInfo;
                VerifyNativeFrames(gifFrames, scan, token);
            }
        }
        else if (gif is not null)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
        else if (count > 1)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Animation);

        return type;
    }

    /// <summary>Ensures that native frame metadata cannot require more decode work than the preflight charged.</summary>
    internal static void VerifyNativeFrames(SKCodecFrameInfo[] frames, ServerEmojiGifInspection inspection,
        CancellationToken token)
    {
        if (frames.Length != inspection.FrameCount && !(frames.Length == 0 && inspection.FrameCount == 1))
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
        var canvasPixels = (long)inspection.Width * inspection.Height;
        var work = (canvasPixels + ServerEmojiLimits.GifFrameMetadataWorkUnits) * inspection.FrameCount;
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            if (frame.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious) work += canvasPixels;
        }

        if (work > inspection.WorkUnits)
            throw new ServerEmojiImageException(ServerEmojiImageFailure.Invalid);
    }
}
