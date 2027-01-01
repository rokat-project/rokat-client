namespace Rokat.Media.Video;

/// <summary>Preserves screen text at source resolution and fits camera and thumbnail subscriptions to their display.</summary>
public static class MediaVideoDisplayPolicy
{
    public static MediaVideoDisplaySize? SelectViewport(MediaTrackSource? source, bool thumbnail,
        MediaVideoDisplaySize? viewport)
    {
        if (thumbnail) return new MediaVideoDisplaySize(320, 180);
        return source == MediaTrackSource.Camera ? viewport : null;
    }

    public static MediaVideoDisplaySize Fit(uint sourceWidth, uint sourceHeight, MediaVideoDisplaySize? viewport)
    {
        if (viewport is not { Width: > 0, Height: > 0 } size || sourceWidth == 0 || sourceHeight == 0)
            return new MediaVideoDisplaySize(checked((int)sourceWidth), checked((int)sourceHeight));
        var scale = Math.Min(1d, Math.Min((double)size.Width / sourceWidth, (double)size.Height / sourceHeight));
        return new MediaVideoDisplaySize(Math.Max(1, (int)Math.Ceiling(sourceWidth * scale)),
            Math.Max(1, (int)Math.Ceiling(sourceHeight * scale)));
    }
}
