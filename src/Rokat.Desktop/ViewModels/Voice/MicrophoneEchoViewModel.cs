using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Presents the acoustic echo check while its dialog is open.</summary>
public sealed partial class MicrophoneEchoViewModel : ObservableObject, IDisposable
{
    private readonly VoiceViewModel _voice;
    private readonly Func<Task> _toggle;
    private bool _disposed;

    internal MicrophoneEchoViewModel(VoiceViewModel voice, Func<Task> toggle)
    {
        _voice = voice;
        _toggle = toggle;
        voice.PropertyChanged += OnVoiceChanged;
    }

    public bool Busy => _voice.Busy;
    public TextValue MicrophoneTestStatus => _voice.MicrophoneTestStatus;
    public bool HasMicrophoneCheckError => _voice.HasMicrophoneCheckError;

    [RelayCommand]
    private Task ToggleMicrophoneEchoCheckAsync()
    {
        return _disposed ? Task.CompletedTask : _toggle();
    }

    private void OnVoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Busy) or nameof(MicrophoneTestStatus) or nameof(HasMicrophoneCheckError))
            OnPropertyChanged(args.PropertyName);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _voice.PropertyChanged -= OnVoiceChanged;
    }

    internal bool Apply(MicrophoneEchoCheckSnapshot? snapshot)
    {
        if (_disposed || _microphoneEchoCheck == snapshot) return false;
        _microphoneEchoCheck = snapshot;
        OnPropertyChanged(nameof(IsMicrophoneEchoRunning));
        OnPropertyChanged(nameof(HasMicrophoneEchoResult));
        OnPropertyChanged(nameof(HasMicrophoneEchoStatus));
        OnPropertyChanged(nameof(MicrophoneEchoButton));
        OnPropertyChanged(nameof(MicrophoneEchoStatus));
        OnPropertyChanged(nameof(MicrophoneEchoResult));
        OnPropertyChanged(nameof(MicrophoneEchoMetrics));
        return true;
    }

    private MicrophoneEchoCheckSnapshot? _microphoneEchoCheck;

    public bool IsMicrophoneEchoRunning => _microphoneEchoCheck?.Stage is
        MicrophoneEchoCheckStage.Preparing or MicrophoneEchoCheckStage.Measuring;

    public bool HasMicrophoneEchoResult => _microphoneEchoCheck?.Stage == MicrophoneEchoCheckStage.Complete;
    public bool HasMicrophoneEchoStatus => IsMicrophoneEchoRunning || HasMicrophoneEchoResult;

    public TextValue MicrophoneEchoButton =>
        TextValue.Resource(IsMicrophoneEchoRunning ? "VoiceEchoCheckStop" : "VoiceEchoCheckStart");

    public TextValue MicrophoneEchoStatus => _microphoneEchoCheck is { Stage: not MicrophoneEchoCheckStage.Idle } check
        ? TextValue.Resource($"VoiceEchoCheckStage_{check.Stage}", TextValue.Number(check.SecondsRemaining, "0"))
        : string.Empty;

    public TextValue MicrophoneEchoResult => _microphoneEchoCheck is { Stage: MicrophoneEchoCheckStage.Complete } check
        ? TextValue.Resource($"VoiceEchoCheckIssue_{check.Issue}")
        : string.Empty;

    public TextValue MicrophoneEchoMetrics => _microphoneEchoCheck is { Stage: MicrophoneEchoCheckStage.Complete } check
        ? TextValue.Resource("VoiceEchoCheckMetrics", FormatMeasurement(check.EchoDelayMilliseconds),
            FormatMeasurement(check.EchoReductionDb),
            check.Correlation is { } correlation ? TextValue.Number(correlation, "0.00") : "—",
            TextValue.Resource(check.EchoCancellationEnabled ? "VoiceEchoCheckAecOn" : "VoiceEchoCheckAecOff"))
        : string.Empty;

    private static TextValue FormatMeasurement(double? value)
    {
        return value is { } number ? TextValue.Number(number, "0.0") : "—";
    }
}
