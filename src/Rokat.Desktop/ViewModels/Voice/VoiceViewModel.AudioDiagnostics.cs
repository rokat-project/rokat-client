using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Manages local microphone monitoring, level meters and acoustic echo checks.</summary>
public sealed partial class VoiceViewModel
{
    [ObservableProperty] public partial double MicrophoneInputLevel { get; set; }
    [ObservableProperty] public partial double MicrophoneOutputLevel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrophoneMonitorPaused))]
    [NotifyPropertyChangedFor(nameof(MicrophoneMonitorHint))]
    public partial bool MicrophoneMonitorEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicrophoneMonitorModeIndex))]
    public partial bool MicrophoneMonitorOriginal { get; set; }

    public int MicrophoneMonitorModeIndex
    {
        get => MicrophoneMonitorOriginal ? 1 : 0;
        set
        {
            if (value is 0 or 1) MicrophoneMonitorOriginal = value == 1;
        }
    }

    partial void OnMicrophoneMonitorOriginalChanged(bool value)
    {
        _microphoneTest?.SetMonitoring(MicrophoneMonitorEnabled, value);
    }

    public bool IsMicrophoneMonitorPaused => MicrophoneMonitorEnabled && IsMicrophoneEchoRunning;

    public MicrophoneMeterViewModel? MicrophoneMeter { get; private set; }

    internal void EnsureMicrophoneMeter()
    {
        if (MicrophoneMeter is not null) return;
        MicrophoneMeter = new MicrophoneMeterViewModel();
        OnPropertyChanged(nameof(MicrophoneMeter));
    }

    private MicrophoneEchoViewModel? _echoCheck;
    private bool IsMicrophoneEchoRunning => _echoCheck?.IsMicrophoneEchoRunning == true;
    private bool HasMicrophoneEchoResult => _echoCheck?.HasMicrophoneEchoResult == true;

    internal MicrophoneEchoViewModel OpenEchoCheck()
    {
        _echoCheck ??= new MicrophoneEchoViewModel(this, ToggleMicrophoneEchoCheckAsync);
        return _echoCheck;
    }

    private void CloseEchoCheck(MicrophoneEchoViewModel check)
    {
        if (!ReferenceEquals(_echoCheck, check)) return;
        _echoCheck = null;
        check.Dispose();
        OnPropertyChanged(nameof(IsMicrophoneMonitorPaused));
    }

    internal async Task CompleteEchoCheckAsync(MicrophoneEchoViewModel echoCheck, bool keepSettingsMonitor)
    {
        try
        {
            if (keepSettingsMonitor) await StopEchoCheckAsync();
            else await StopMicrophoneTestAsync();
        }
        finally
        {
            CloseEchoCheck(echoCheck);
        }
    }

    private void SetMicrophoneFailure(Exception error,
        MicrophoneTestFailureCode fallbackCode = MicrophoneTestFailureCode.Unknown)
    {
        var code = MicrophoneTestException.Classify(error, fallbackCode).Code;
        MicrophoneTestStatus = TextValue.Resource($"VoiceMicrophoneFailure_{code}");
    }

    private void ResetMicrophoneMeasurements()
    {
        var wasEchoRequested = _microphoneEchoRequested;
        _microphoneEchoRequested = false;
        _microphoneTest?.CancelEchoCheck();
        UpdateMicrophoneEchoDiagnostics(null);
        if (wasEchoRequested && _microphoneTest is { } test)
            _ = RunAudioSettingsAsync(() => StopIdleMicrophoneTestCoreAsync(test));
    }

    private Task StopIdleMicrophoneTestCoreAsync(MicrophoneTestSession expected)
    {
        return ReferenceEquals(_microphoneTest, expected) && !_microphoneEchoRequested && !MicrophoneMonitorEnabled
            ? StopMicrophoneTestCoreAsync()
            : Task.CompletedTask;
    }

    private Task ToggleMicrophoneEchoCheckAsync()
    {
        var version = Interlocked.Read(ref _microphoneTestStopVersion);
        return RunAudioSettingsAsync(async () =>
        {
            if (_disposed || version != Interlocked.Read(ref _microphoneTestStopVersion)) return;
            if (IsMicrophoneEchoRunning)
            {
                _microphoneEchoRequested = false;
                _microphoneTest?.CancelEchoCheck();
                UpdateMicrophoneEchoDiagnostics(_microphoneTest?.EchoDiagnostics.GetSnapshot());
                if (!MicrophoneMonitorEnabled)
                    await StopMicrophoneTestCoreAsync().ConfigureAwait(true);
                return;
            }

            _microphoneEchoRequested = true;
            if (_microphoneTest is null) await StartMicrophoneTestCoreAsync(version).ConfigureAwait(true);
            if (_microphoneTest is not { } test || version != Interlocked.Read(ref _microphoneTestStopVersion))
            {
                _microphoneEchoRequested = false;
                return;
            }

            test.StartEchoCheck();
            UpdateMicrophoneEchoDiagnostics(test.EchoDiagnostics.GetSnapshot());
        });
    }

    private void UpdateMicrophoneEchoDiagnostics(MicrophoneEchoCheckSnapshot? snapshot)
    {
        if (_echoCheck?.Apply(snapshot) == true) OnPropertyChanged(nameof(IsMicrophoneMonitorPaused));
    }
}
