namespace Rokat.Desktop.Services.Files;

/// <summary>Stops a playback session synchronously and exposes its pending resource release.</summary>
internal interface IFilePlaybackSession
{
    Task StopAndGetRelease();
}

/// <summary>Coordinates the active file playback session on the desktop UI thread without retaining its owner.</summary>
internal static class FilePlaybackCoordinator
{
    private static WeakReference<IFilePlaybackSession>? _active;

    internal static Task Activate(IFilePlaybackSession session)
    {
        var previousRelease = Task.CompletedTask;
        if (_active?.TryGetTarget(out var previous) == true && !ReferenceEquals(previous, session))
            previousRelease = previous.StopAndGetRelease();

        _active = new WeakReference<IFilePlaybackSession>(session);
        return previousRelease;
    }

    internal static void StopActive()
    {
        if (_active?.TryGetTarget(out var session) == true)
            _ = session.StopAndGetRelease();
    }
}
