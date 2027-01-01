namespace Rokat.Media.Audio;

/// <summary>Controls the local noise floor during voice pauses. Gain ranges from zero (off) to one.</summary>
public interface IAudioComfortNoiseControl
{
    void SetComfortNoiseGain(float gain);
}
