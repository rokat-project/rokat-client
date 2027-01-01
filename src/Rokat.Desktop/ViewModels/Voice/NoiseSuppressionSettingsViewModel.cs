using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Available microphone noise suppression algorithms.</summary>
public enum NoiseSuppressionMode { Off, Normal, Ai }

/// <summary>Offers mutually exclusive microphone suppression modes and their remembered strengths.</summary>
public sealed partial class NoiseSuppressionSettingsViewModel : ObservableObject
{
    private readonly VoiceViewModel _voice;
    private NoiseSuppressionMode _mode;

    internal NoiseSuppressionSettingsViewModel(VoiceViewModel voice, DesktopAudioPreferences preferences)
    {
        _voice = voice;
        _mode = ReadMode(preferences);
        NormalLevel = preferences.PreferredNoiseSuppressionLevel ?? preferences.WebRtc.NoiseSuppressionLevel;
    }

    private static NoiseSuppressionMode ReadMode(DesktopAudioPreferences preferences) =>
        preferences.DpdfNetEnabled ? NoiseSuppressionMode.Ai :
        preferences.WebRtc.NoiseSuppressionEnabled ? NoiseSuppressionMode.Normal : NoiseSuppressionMode.Off;

    internal VoiceNoiseSuppressionLevel NormalLevel { get; private set; }

    internal void Reset(DesktopAudioPreferences defaults)
    {
        NormalLevel = defaults.WebRtc.NoiseSuppressionLevel;
        Mode = ReadMode(defaults);
        RefreshStrength();
    }

    [RelayCommand]
    private void SelectMode(NoiseSuppressionMode mode) => Mode = mode;

    public bool IsOff => Mode == NoiseSuppressionMode.Off;
    public bool IsNormal => Mode == NoiseSuppressionMode.Normal;
    public bool IsAi => Mode == NoiseSuppressionMode.Ai;

    public NoiseSuppressionMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value) || !SetProperty(ref _mode, value)) return;
            _voice.ApplyNoiseSuppressionMode();
            OnPropertyChanged(nameof(IsOff));
            OnPropertyChanged(nameof(IsNormal));
            OnPropertyChanged(nameof(IsAi));
            OnPropertyChanged(nameof(HasStrength));
            RefreshStrength();
        }
    }

    public bool HasStrength => Mode != NoiseSuppressionMode.Off;
    public double Strength
    {
        get => IsAi ? _voice.DpdfNetSuppressionLevel : (int)NormalLevel + 1;
        set
        {
            if (IsOff || !double.IsFinite(value)) return;
            var level = (int)Math.Round(Math.Clamp(value, 1, 4));
            if (Strength.Equals(level)) return;
            if (IsAi) _voice.DpdfNetSuppressionLevel = level;
            else
            {
                NormalLevel = (VoiceNoiseSuppressionLevel)(level - 1);
                _voice.ApplyWebRtcPreferences();
                RefreshStrength();
            }
        }
    }

    public TextValue StrengthLabel => TextValue.Resource((int)Math.Round(Strength) switch
    {
        1 => "VoiceLevelLow",
        2 => "VoiceLevelModerate",
        3 => "VoiceLevelHigh",
        _ => "VoiceDpdfNetNoiseMaximum"
    });

    internal void RefreshStrength()
    {
        OnPropertyChanged(nameof(Strength));
        OnPropertyChanged(nameof(StrengthLabel));
    }
}
