namespace Rokat.Media.Audio;

/// <summary>Controls local master output gain independently of participant volume and deafen.</summary>
public interface IAudioOutputVolumeControl
{
    void SetOutputGain(float gain);
}
