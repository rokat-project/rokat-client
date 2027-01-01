using System.Security.Cryptography;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Images;
using Rokat.Media.Diagnostics;
using SkiaSharp;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Shares a profile's first frame and encoded animation without retaining decoded animation frames.</summary>
public sealed partial class ClientCache
{
    private const long MaximumProfileFrameBytes = 64L * 1024 * 1024;

    private static readonly Lock ProfileDecodeFailureGate = new();

    private static readonly Dictionary<string, ProfileDecodeFailureWindow> ProfileDecodeFailures =
        new(StringComparer.Ordinal);

    private static readonly TimeSpan ProfileDecodeFailureInterval = TimeSpan.FromMinutes(1);

    internal async Task<ProfileImageLease> ReadProfileImageAsync(ProfileAvatarContent content,
        CancellationToken token, bool serverEmoji = false)
    {
        CheckProfileMediaSize(content, serverEmoji);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = lifetime.Token;
        // Hashing a large upload also belongs off the dispatcher. The digest identifies
        // the content version and intrinsic dimensions; the remaining key fixes the sizing policy.
        var digest = await Task.Run(() => Convert.ToHexString(SHA256.HashData(content.Bytes)), token)
            .ConfigureAwait(false);
        var role = serverEmoji ? "server-emoji:v1" : "profile-image:v2";
        var id = $"{role}:{content.ContentType}:{digest}:{MaximumProfileFrameBytes}";
        while (true)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (Find<CachedProfileImage>(id) is { } resident) return resident.Acquire();
            }

            var prepared =
                await LoadSharedAsync(id, readToken => PrepareProfileImageAsync(id, content, readToken, serverEmoji),
                    token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                // Admission may evict an idle result before this waiter acquires it.
                if (ReferenceEquals(Find<CachedProfileImage>(id), prepared)) return prepared.Acquire();
            }
        }
    }

    private static void CheckProfileMediaSize(ProfileAvatarContent content, bool serverEmoji)
    {
        var maximum = serverEmoji ? ServerEmojiLimits.MaximumUploadBytes : ProfileConstants.MaximumBannerUploadBytes;
        if (content.Bytes.Length < 1 || content.Bytes.Length > maximum)
            throw new InvalidDataException("Invalid profile media size.");
    }

    private async Task<CachedProfileImage> PrepareProfileImageAsync(string id, ProfileAvatarContent content,
        CancellationToken token, bool serverEmoji)
    {
        using var deadline = serverEmoji ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        deadline?.CancelAfter(ServerEmojiLimits.GifQueueTimeout);
        var decodeToken = deadline?.Token ?? token;
        await _decodeGate.WaitAsync(decodeToken).ConfigureAwait(false);
        try
        {
            deadline?.CancelAfter(ServerEmojiLimits.GifProcessingTimeout);
            token = decodeToken;
            if (Find<CachedProfileImage>(id) is { } resident) return resident;
            CheckProfileMediaSize(content, serverEmoji);
            ProfileImagePlan plan;
            var gif = serverEmoji
                ? await Task.Run(() => ServerEmojiImageProcessor.Preflight(content.Bytes, token), token)
                    .ConfigureAwait(false)
                : null;
            // Probing also indexes compressed frame metadata. Emoji preflight gives an explicit
            // frame count before native allocation, including very small, long animations.
            var probeBytes = 8L * content.Bytes.Length + (long)(gif?.FrameCount ?? 0) * 128 + 65536;
            using (await ReserveAsync(probeBytes, token).ConfigureAwait(false))
            {
                try
                {
                    plan = await Task.Run(() => InspectProfileImage(content, serverEmoji, gif, token), token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (IsProfileDecodeFailure(exception, token))
                {
                    ReportProfileDecodeFailure(exception, "Inspect");
                    throw;
                }
            }

            var budget = await ReserveAsync(plan.PeakBytes, token).ConfigureAwait(false);
            Bitmap? image = null;
            try
            {
                try
                {
                    image = await Task.Run(() => DecodeProfileImage(content, plan, serverEmoji, gif, token), token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (IsProfileDecodeFailure(exception, token))
                {
                    ReportProfileDecodeFailure(exception, "Decode");
                    throw;
                }

                token.ThrowIfCancellationRequested();
                budget.ShrinkTo(plan.ResidentBytes);
                var cached = new CachedProfileImage(this, image, plan.Animation, budget);
                Publish(id, cached, () => cached.Leases == 0 && !_pending.ContainsKey(id), cached.RetireAsync, token);
                image = null;
                return cached;
            }
            catch
            {
                image?.Dispose();
                budget.Dispose();
                throw;
            }
        }
        finally
        {
            _decodeGate.Release();
        }
    }

    private static bool IsProfileDecodeFailure(Exception exception, CancellationToken token) =>
        exception is not OperationCanceledException && !token.IsCancellationRequested &&
        exception is not CacheBudgetException and not OutOfMemoryException;

    private static void ReportProfileDecodeFailure(Exception exception, string stage)
    {
        var now = Environment.TickCount64;
        long count;
        lock (ProfileDecodeFailureGate)
        {
            if (ProfileDecodeFailures.TryGetValue(stage, out var previous) && now < previous.NextLogAt)
            {
                ProfileDecodeFailures[stage] = previous with { Count = previous.Count + 1 };
                return;
            }

            count = ProfileDecodeFailures.GetValueOrDefault(stage)?.Count + 1 ?? 1;
            ProfileDecodeFailures[stage] = new ProfileDecodeFailureWindow(
                now + (long)ProfileDecodeFailureInterval.TotalMilliseconds, 0);
        }

        ClientFailureDiagnostics.Record(exception, "ProfileImage.Decode",
            stage: stage, failureCode: "ImageDecodeFailed", count: count);
    }

    private sealed record ProfileDecodeFailureWindow(long NextLogAt, long Count);

    private static ProfileImagePlan InspectProfileImage(ProfileAvatarContent content, bool serverEmoji,
        ServerEmojiGifInspection? gif, CancellationToken token)
    {
        using var data = SKData.CreateCopy(content.Bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid profile media.");
        if (serverEmoji)
            ServerEmojiImageProcessor.InspectCodec(codec, gif, token, out _, content.ContentType);
        else
            AvatarImageProcessor.Validate(codec);
        var animation = serverEmoji
            ? AnimatedImageSource.FromServerEmoji(content.Bytes, codec, gif)
            : AnimatedImageSource.FromProfile(content.Bytes, codec);
        var sourceBytes = (long)codec.Info.Width * codec.Info.Height * 4;
        var scale = Math.Min(1d, Math.Sqrt(MaximumProfileFrameBytes / (double)sourceBytes));
        var width = Math.Max(1, (int)(codec.Info.Width * scale));
        var height = Math.Max(1, (int)(codec.Info.Height * scale));
        var targetBytes = (long)width * height * 4;
        // Charge both the bitmap backing store and a render-side copy. Scratch covers
        // source/compositing buffers, resize, native encoded data and the caller's bytes.
        var residentBytes = targetBytes * 2 + (animation?.EncodedBytes ?? 0) + 65536;
        return new ProfileImagePlan(width, height, animation, residentBytes,
            checked(residentBytes + sourceBytes * 3 + targetBytes * 2 + content.Bytes.Length * 2L +
                    (long)codec.FrameCount * 128));
    }

    private static WriteableBitmap DecodeProfileImage(ProfileAvatarContent content, ProfileImagePlan plan,
        bool serverEmoji, ServerEmojiGifInspection? gif, CancellationToken token)
    {
        // Inspection has already reserved the full metadata/canvas budget. Reconfirm it
        // for the codec that decodes the still frame, before allocating its pixels.
        using var data = SKData.CreateCopy(content.Bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid profile media.");
        if (serverEmoji)
            ServerEmojiImageProcessor.InspectCodec(codec, gif, token, out _, content.ContentType, verifyFrames: false);
        else
            AvatarImageProcessor.Validate(codec);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        token.ThrowIfCancellationRequested();
        using var pixels = new SKBitmap(info);
        var result = codec.GetPixels(info, pixels.GetPixels(), pixels.RowBytes, new SKCodecOptions(0));
        if (result != SKCodecResult.Success && !(!serverEmoji && result == SKCodecResult.IncompleteInput))
            throw new InvalidDataException("Unable to decode the profile image.");
        using var resized = plan.Width != info.Width || plan.Height != info.Height
            ? pixels.Resize(new SKImageInfo(plan.Width, plan.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                  new SKSamplingOptions(SKFilterMode.Linear)) ??
              throw new InvalidDataException("Unable to resize profile frame.")
            : null;
        var source = resized ?? pixels;
        token.ThrowIfCancellationRequested();
        return new WriteableBitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, source.GetPixels(),
            new PixelSize(source.Width, source.Height), new Vector(96, 96), source.RowBytes);
    }

    private sealed record ProfileImagePlan(
        int Width,
        int Height,
        AnimatedImageSource? Animation,
        long ResidentBytes,
        long PeakBytes);

    /// <summary>Keeps a first frame and compressed source alive until the final view releases its lease.</summary>
    internal sealed class ProfileImageLease : IDisposable
    {
        private CachedProfileImage? _owner;

        internal ProfileImageLease(CachedProfileImage owner)
        {
            _owner = owner;
        }

        public Bitmap? Image => _owner?.Image;
        public AnimatedImageSource? Animation => _owner?.Animation;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
        }
    }

    /// <summary>Owns a static preview and compressed animation and defers disposal across active borrowers and cache resets.</summary>
    internal sealed class CachedProfileImage(
        ClientCache cache,
        Bitmap image,
        AnimatedImageSource? animation,
        IDisposable budget)
    {
        private bool _retired;
        private bool _disposed;
        public Bitmap Image { get; } = image;
        public AnimatedImageSource? Animation { get; } = animation;
        public int Leases { get; private set; }

        public ProfileImageLease Acquire()
        {
            ObjectDisposedException.ThrowIf(_retired, this);
            Leases++;
            return new ProfileImageLease(this);
        }

        public Task RetireAsync()
        {
            lock (cache._gate)
            {
                _retired = true;
                DisposeIfUnused();
            }

            return Task.CompletedTask;
        }

        public void ReleaseLease()
        {
            lock (cache._gate)
            {
                Leases--;
                DisposeIfUnused();
            }

            cache.OnImageIdle();
        }

        private void DisposeIfUnused()
        {
            if (!_retired || Leases != 0 || _disposed) return;
            _disposed = true;
            try
            {
                Image.Dispose();
            }
            finally
            {
                budget.Dispose();
            }
        }
    }
}
