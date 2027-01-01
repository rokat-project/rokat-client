namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Tracks camera polling and rejects stale audio discovery results.</summary>
internal sealed class VideoSourceRequests
{
    internal static readonly TimeSpan CameraPollingFallback = TimeSpan.FromSeconds(15);
    internal long? LastCameraDiscovery;
    private long _audioVersion;
    private long _appliedAudioVersion;
    private int _failureLogged;

    public long BeginAudio() => Interlocked.Increment(ref _audioVersion);
    public bool IsCurrent(long version) => version == Volatile.Read(ref _audioVersion);
    public bool TryApply(long version)
    {
        if (version <= _appliedAudioVersion) return false;
        _appliedAudioVersion = version;
        return true;
    }
    public bool RecordFailure() => Interlocked.Exchange(ref _failureLogged, 1) == 0;

    public void ClearFailure()
    {
        if (Volatile.Read(ref _failureLogged) != 0) Interlocked.Exchange(ref _failureLogged, 0);
    }
}
