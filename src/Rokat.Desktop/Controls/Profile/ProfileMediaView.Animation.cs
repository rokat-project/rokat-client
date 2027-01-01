using Avalonia;
using Avalonia.Media;
using Avalonia.Skia;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Services.Images;
using SkiaSharp;

namespace Rokat.Desktop.Controls.Profile;

/// <summary>Streams cropped profile animations to the compositor with a fixed number of pixel buffers.</summary>
public sealed partial class ProfileMediaView
{
    private readonly GifAnimationController _animation;

    private void StartAnimation(AnimatedImageSource source)
    {
        _animation.Start(source,
            () => ShouldAnimate && ReferenceEquals(_imageLease?.Animation, source),
            playback => new ProfileAnimationHandler(playback, source.Width, source.Height),
            () =>
            {
                UpdateAnimationPresentation();
                InvalidateVisual();
            });
    }

    private void UpdateAnimationPresentation()
    {
        if (!_animation.IsActive) return;
        _animation.Update(Bounds.Size, new AnimationPresentation(Bounds.Size, CropViewport, Crop, Stretch));
    }

    private void StopAnimation()
    {
        _animation.Stop();
    }

    private sealed record AnimationPresentation(Size Size, Rect? CropViewport, ProfileCropDto? Crop, Stretch Stretch);

    /// <summary>Draws the current worker snapshot with the same framing as the static first frame.</summary>
    private sealed class ProfileAnimationHandler(GifPlayback animation, int width, int height)
        : GifAnimationVisual<AnimationPresentation>(animation)
    {
        protected override void DrawFrame(ImmediateDrawingContext context, GifPlayback playback,
            AnimationPresentation presentation)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            var destination = ImageDestination(new Size(width, height), presentation.Size,
                presentation.CropViewport, presentation.Crop, presentation.Stretch);
            if (destination.Width <= 0 || destination.Height <= 0) return;
            using var lease = feature.Lease();
            playback.Draw(lease.SkCanvas, new SKRect(0, 0, width, height),
                new SKRect((float)destination.X, (float)destination.Y, (float)destination.Right,
                    (float)destination.Bottom));
        }
    }
}
