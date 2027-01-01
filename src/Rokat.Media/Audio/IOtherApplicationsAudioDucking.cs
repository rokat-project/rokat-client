namespace Rokat.Media.Audio;

/// <summary>Temporarily lowers other applications without changing Rokat playback or the device volume.</summary>
public interface IOtherApplicationsAudioDucking : IDisposable
{
    /// <summary>Requests attenuation relative to each application's normal volume; inactive restores that volume.</summary>
    void SetDucking(bool active, float volume);
}
