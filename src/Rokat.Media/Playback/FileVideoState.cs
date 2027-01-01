namespace Rokat.Media.Playback;

/// <summary>Provides the current time, duration and playback state without platform handles.</summary>
public sealed record FileVideoState(
    long Time,
    long Length,
    bool IsPlaying,
    bool CanSeek,
    bool Ended,
    bool Failed,
    bool IsBuffering = false)
{
    public static FileVideoState Empty { get; } = new(0, 0, false, false, false, false);
}

/// <summary>Identifies a decoded frame by dimensions and revision.</summary>
public sealed record FileVideoFrame(int Width, int Height, long Revision)
{
    public static FileVideoFrame Empty { get; } = new(0, 0, 0);
}
