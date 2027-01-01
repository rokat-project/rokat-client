using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Media.Audio;
using Rokat.Media.Input;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists stable audio devices, processing choices and independent voice and event sound levels.</summary>
internal sealed class DesktopAudioPreferences
{
    private static string FilePath => DesktopDataDirectory.File("audio.json");
    private static string? _lastOutputId;
    private static double? _lastEventSoundGainPercent;
    private static (bool Enabled, double VolumePercent)? _lastOtherApplicationsDucking;
    private volatile bool _pushToTalkSoundsEnabled = true;
    public static event Action<string>? OutputChanged;
    public static event Action<double>? EventSoundVolumeChanged;
    public static event Action<bool, double>? OtherApplicationsDuckingChanged;
    public string InputId { get; set; } = "default";
    public string OutputId { get; set; } = "default";
    public double MicrophoneGainPercent { get; set; } = 100;
    public double OutputGainPercent { get; set; } = 100;
    public bool IsComfortNoiseEnabled { get; set; }
    public double ComfortNoiseVolumePercent { get; set; } = 10;
    public double EventSoundGainPercent { get; set; } = 100;
    public bool PushToTalkSoundsEnabled
    {
        get => _pushToTalkSoundsEnabled;
        set => _pushToTalkSoundsEnabled = value;
    }
    public bool IsOtherApplicationsDuckingEnabled { get; set; }
    public double OtherApplicationsVolumePercent { get; set; } = 80;
    public bool DpdfNetEnabled { get; set; } = true;
    public double DpdfNetAttenuationLimitDb { get; set; } = 20;
    public bool PushToTalk { get; set; }
    public GlobalHotkeyKey[] PushToTalkKeys { get; set; } = [GlobalHotkeyKey.F8];
    public bool AutomaticSoundLevelingEnabled { get; set; }
    public bool SpeechActivationEnabled { get; set; } = true;
    public double SpeechActivationThreshold { get; set; } = 50;
    public VoiceNoiseSuppressionLevel? PreferredNoiseSuppressionLevel { get; set; }

    public WebRtcProcessingSettings WebRtc { get; set; } = new()
    {
        HighPassFilterEnabled = true,
        NoiseSuppressionEnabled = false,
        NoiseSuppressionLevel = VoiceNoiseSuppressionLevel.Low
    };

    public static DesktopAudioPreferences Load()
    {
        var value = DesktopJsonFile.Read<DesktopAudioPreferences>(FilePath, RokatDesktopJsonContext.Default.DesktopAudioPreferences) ??
                    new DesktopAudioPreferences();
        if (string.IsNullOrWhiteSpace(value.InputId)) value.InputId = "default";
        if (string.IsNullOrWhiteSpace(value.OutputId)) value.OutputId = "default";
        value.PushToTalkKeys = value.PushToTalkKeys is { Length: > 0 } keys &&
                               keys.All(Enum.IsDefined) && keys.Distinct().Count() == keys.Length
            ? keys
            : [GlobalHotkeyKey.F8];
        if (value.PreferredNoiseSuppressionLevel is { } preferredNoiseLevel && !Enum.IsDefined(preferredNoiseLevel))
            value.PreferredNoiseSuppressionLevel = null;
        value.MicrophoneGainPercent = double.IsFinite(value.MicrophoneGainPercent)
            ? Math.Clamp(value.MicrophoneGainPercent, 0, 200)
            : 100;
        value.OutputGainPercent = double.IsFinite(value.OutputGainPercent)
            ? Math.Clamp(value.OutputGainPercent, 0, 200)
            : 100;
        value.ComfortNoiseVolumePercent = NormalizeComfortNoiseVolume(value.ComfortNoiseVolumePercent);
        value.EventSoundGainPercent = NormalizeEventSoundGain(value.EventSoundGainPercent);
        value.OtherApplicationsVolumePercent = double.IsFinite(value.OtherApplicationsVolumePercent)
            ? Math.Clamp(value.OtherApplicationsVolumePercent, 0, 100)
            : 80;
        value.WebRtc ??= new WebRtcProcessingSettings();
        try
        {
            value.WebRtc.Validate();
        }
        catch (ArgumentOutOfRangeException)
        {
            value.WebRtc = new WebRtcProcessingSettings();
        }

        value.WebRtc = value.WebRtc.WithExclusiveNoiseSuppression(value.DpdfNetEnabled);
        value.NormalizeNeuralProcessingParameters();
        return value;
    }

    public void Save()
    {
        ComfortNoiseVolumePercent = NormalizeComfortNoiseVolume(ComfortNoiseVolumePercent);
        EventSoundGainPercent = NormalizeEventSoundGain(EventSoundGainPercent);
        WebRtc = WebRtc.WithExclusiveNoiseSuppression(DpdfNetEnabled);
        NormalizeNeuralProcessingParameters();
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.DesktopAudioPreferences);
            if (!string.Equals(_lastOutputId, OutputId, StringComparison.Ordinal))
            {
                _lastOutputId = OutputId;
                OutputChanged?.Invoke(OutputId);
            }

            if (!Nullable.Equals(_lastEventSoundGainPercent, EventSoundGainPercent))
            {
                _lastEventSoundGainPercent = EventSoundGainPercent;
                EventSoundVolumeChanged?.Invoke(EventSoundGainPercent);
            }

            var ducking = (Enabled: IsOtherApplicationsDuckingEnabled,
                VolumePercent: OtherApplicationsVolumePercent);
            if (_lastOtherApplicationsDucking == ducking) return;

            _lastOtherApplicationsDucking = ducking;
            OtherApplicationsDuckingChanged?.Invoke(ducking.Enabled, ducking.VolumePercent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Logger.WriteSafeFailure(exception, "SaveDesktopAudioPreferences");
        }
    }

    internal static double NormalizeDpdfNetAttenuationLimit(double value)
    {
        return !double.IsFinite(value) || value <= 30 ? 20 : value <= 50 ? 40 : value <= 70 ? 60 : 80;
    }

    internal static double NormalizeSpeechActivationThreshold(double value)
    {
        return !double.IsFinite(value) ? 50 : value >= 60 ? 70 : value >= 40 ? 50 : 30;
    }

    internal static double NormalizeEventSoundGain(double value)
    {
        return double.IsFinite(value) ? Math.Clamp(value, 0, 200) : 100;
    }

    internal static double NormalizeComfortNoiseVolume(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 10;

    private void NormalizeNeuralProcessingParameters()
    {
        DpdfNetAttenuationLimitDb = NormalizeDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb);
        SpeechActivationThreshold = NormalizeSpeechActivationThreshold(SpeechActivationThreshold);
    }
}
