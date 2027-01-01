using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Applies audio preferences and manages microphone monitoring and output tests.</summary>
public sealed partial class VoiceViewModel
{
    private readonly Func<CancellationToken, Task<MicrophoneTestSession>>? _createMicrophoneTest;
    private volatile MicrophoneTestSession? _microphoneTest;
    private DispatcherTimer? _microphoneTestTimer;
    private static readonly TimeSpan MicrophoneEchoInterval = TimeSpan.FromMilliseconds(125);
    private long? _lastMicrophoneEchoUpdate;
    private SpeechActivationState? _lastMicrophoneSpeechState;
    private MicrophoneEchoCheckStage? _lastMicrophoneEchoStage;
    private bool _loadingAudioPreferences;
    private volatile bool _microphoneEchoRequested;
    private bool _updatingMicrophoneMonitor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMicrophoneCheckError))]
    public partial TextValue MicrophoneTestStatus { get; private set; } = string.Empty;

    public bool HasMicrophoneCheckError => !TextValue.IsEmpty(MicrophoneTestStatus);

    private long _microphoneTestStopVersion;
    private VoiceNoiseSuppressionState? _microphoneTestNoiseState;
    private readonly OutputPreviewSession _outputPreview = new();
    [ObservableProperty] public partial double OutputVolume { get; set; }
    [ObservableProperty] public partial bool IsComfortNoiseEnabled { get; set; }
    [ObservableProperty] public partial double ComfortNoiseVolumePercent { get; set; }
    [ObservableProperty] public partial bool IsOtherApplicationsDuckingEnabled { get; set; }
    [ObservableProperty] public partial double OtherApplicationsVolumePercent { get; set; } = 80;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicrophoneMonitorHint))]
    public partial bool IsLocalMicrophoneRunning { get; set; }

    public TextValue MicrophoneMonitorHint => MicrophoneMonitorEnabled && IsLocalMicrophoneRunning
        ? TextValue.Resource("VoiceMicrophoneListenRoomMuted")
        : TextValue.Resource("VoiceMicrophoneListenHint");

    [ObservableProperty] public partial bool AutomaticSoundLevelingEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DpdfNetSuppressionLevel))]
    public partial double DpdfNetAttenuationLimitDb { get; set; } = 20;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeechSensitivity))]
    [NotifyPropertyChangedFor(nameof(SpeechSensitivityLabel))]
    public partial double SpeechActivationThreshold { get; set; } = 50;

    public double DpdfNetSuppressionLevel
    {
        get => DesktopAudioPreferences.NormalizeDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb) / 20;
        set => DpdfNetAttenuationLimitDb = 20 * (double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, 1, 4))
            : 1);
    }

    public double SpeechSensitivity
    {
        get => (90 - DesktopAudioPreferences.NormalizeSpeechActivationThreshold(SpeechActivationThreshold)) / 20;
        set => SpeechActivationThreshold = 90 - 20 * (double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, 1, 3))
            : 2);
    }

    public TextValue SpeechSensitivityLabel => TextValue.Resource((int)SpeechSensitivity switch
    {
        1 => "VoiceLevelLow",
        2 => "VoiceLevelModerate",
        _ => "VoiceLevelHigh"
    });

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeechActivationStatusText))]
    [NotifyPropertyChangedFor(nameof(ErrorText))]
    public partial bool SpeechActivationEnabled { get; set; }

    public TextValue SpeechActivationStatusText
    {
        get
        {
            if (!SpeechActivationEnabled) return string.Empty;
            if (PushToTalk) return TextValue.Resource("VoiceSpeechActivationPushToTalk");
            var state = _microphoneTest?.SpeechActivationState ??
                        _media?.SpeechActivationState ?? SpeechActivationState.Disabled;
            return state == SpeechActivationState.Disabled ? string.Empty :
                TextValue.Resource($"VoiceSpeechActivationState_{state}");
        }
    }

    [ObservableProperty] public partial bool WebRtcEchoEnabled { get; set; }
    [ObservableProperty] public partial double WebRtcEchoDelay { get; set; } = 40;
    [ObservableProperty] public partial bool WebRtcGainEnabled { get; set; } = true;
    [ObservableProperty] public partial bool WebRtcHighPassEnabled { get; set; }
    [ObservableProperty] public partial bool WebRtcPreAmpEnabled { get; set; }
    [ObservableProperty] public partial double WebRtcPreAmpGain { get; set; } = 1;

    private void LoadWebRtcPreferences(WebRtcProcessingSettings? settings = null)
    {
        var value = settings ?? _audioPreferences.WebRtc;
        var wasLoading = _loadingAudioPreferences;
        _loadingAudioPreferences = true;
        try
        {
            WebRtcEchoEnabled = value.EchoCancellationEnabled;
            WebRtcEchoDelay = value.EchoDelayMilliseconds;
            WebRtcGainEnabled = value.AutomaticGainControlEnabled;
            WebRtcHighPassEnabled = value.HighPassFilterEnabled;
            WebRtcPreAmpEnabled = value.PreAmplifierEnabled;
            WebRtcPreAmpGain = value.PreAmplifierGain;
        }
        finally
        {
            _loadingAudioPreferences = wasLoading;
        }
    }

    private WebRtcProcessingSettings BuildWebRtcSettings() => AudioProcessingSettingsFactory.Create(
        WebRtcEchoEnabled, WebRtcEchoDelay, WebRtcNoiseEnabled, WebRtcGainEnabled,
        WebRtcHighPassEnabled, WebRtcPreAmpEnabled, WebRtcPreAmpGain, DpdfNetEnabled, NoiseSuppression.NormalLevel);

    internal void ApplyWebRtcPreferences()
    {
        if (_loadingAudioPreferences || _disposed) return;
        var settings = BuildWebRtcSettings();
        _audioPreferences.WebRtc = settings;
        _audioPreferences.PreferredNoiseSuppressionLevel = NoiseSuppression.NormalLevel;
        _audioPreferences.DpdfNetEnabled = DpdfNetEnabled;
        _audioPreferences.Save();
        _media?.SetWebRtcSettings(settings);
        _microphoneTest?.SetWebRtcSettings(settings);
        _media?.SetDpdfNetEnabled(DpdfNetEnabled);
        _microphoneTest?.SetDpdfNetEnabled(DpdfNetEnabled);
        ResetMicrophoneMeasurements();
    }

    private MicrophoneActivationSettings BuildMicrophoneActivation()
    {
        return new MicrophoneActivationSettings(AutomaticSoundLevelingEnabled, SpeechActivationEnabled && !PushToTalk,
            (float)(SpeechActivationThreshold / 100));
    }

    partial void OnDpdfNetAttenuationLimitDbChanged(double value)
    {
        if (DpdfNetEnabled) NoiseSuppression.RefreshStrength();
        if (_loadingAudioPreferences || _disposed) return;
        var normalized = DesktopAudioPreferences.NormalizeDpdfNetAttenuationLimit(value);
        if (!value.Equals(normalized))
        {
            DpdfNetAttenuationLimitDb = normalized;
            return;
        }

        _audioPreferences.DpdfNetAttenuationLimitDb = normalized;
        _audioPreferences.Save();
        _media?.SetDpdfNetAttenuationLimit(normalized);
        _microphoneTest?.SetDpdfNetAttenuationLimit(normalized);
        ResetMicrophoneMeasurements();
    }

    partial void OnSpeechActivationThresholdChanged(double value)
    {
        if (_loadingAudioPreferences || _disposed) return;
        var normalized = DesktopAudioPreferences.NormalizeSpeechActivationThreshold(value);
        if (!value.Equals(normalized))
        {
            SpeechActivationThreshold = normalized;
            return;
        }

        _audioPreferences.SpeechActivationThreshold = normalized;
        ApplyMicrophoneActivation();
    }

    partial void OnSpeechActivationEnabledChanged(bool value)
    {
        if (_loadingAudioPreferences || _disposed) return;
        if (value)
        {
            AutomaticSoundLevelingEnabled = false;
            PushToTalk = false;
        }

        _audioPreferences.SpeechActivationEnabled = value;
        _audioPreferences.Save();
        _media?.SetMicrophoneActivation(BuildMicrophoneActivation());
        _microphoneTest?.SetMicrophoneActivation(BuildMicrophoneActivation());
        ResetMicrophoneMeasurements();
    }

    private void ApplyMicrophoneActivation()
    {
        if (_loadingAudioPreferences || _disposed) return;
        var settings = BuildMicrophoneActivation();
        _audioPreferences.AutomaticSoundLevelingEnabled = AutomaticSoundLevelingEnabled;
        _audioPreferences.Save();
        _media?.SetMicrophoneActivation(settings);
        _microphoneTest?.SetMicrophoneActivation(settings);
        ResetMicrophoneMeasurements();
    }

    partial void OnAutomaticSoundLevelingEnabledChanged(bool value)
    {
        if (_loadingAudioPreferences || _disposed) return;
        if (value) SpeechActivationEnabled = false;
        ApplyMicrophoneActivation();
    }

    [RelayCommand]
    private void ResetAudioProcessing()
    {
        var defaults = new DesktopAudioPreferences();
        _loadingAudioPreferences = true;
        try
        {
            LoadWebRtcPreferences(defaults.WebRtc);
            NoiseSuppression.Reset(defaults);
            DpdfNetAttenuationLimitDb = defaults.DpdfNetAttenuationLimitDb;
            AutomaticSoundLevelingEnabled = defaults.AutomaticSoundLevelingEnabled;
            SpeechActivationEnabled = defaults.SpeechActivationEnabled;
            SpeechActivationThreshold = defaults.SpeechActivationThreshold;
            MicrophoneVolume = defaults.MicrophoneGainPercent;
        }
        finally
        {
            _loadingAudioPreferences = false;
        }

        var settings = BuildWebRtcSettings();
        _audioPreferences.WebRtc = settings;
        _audioPreferences.PreferredNoiseSuppressionLevel = NoiseSuppression.NormalLevel;
        _audioPreferences.DpdfNetEnabled = DpdfNetEnabled;
        _audioPreferences.DpdfNetAttenuationLimitDb = DpdfNetAttenuationLimitDb;
        _audioPreferences.AutomaticSoundLevelingEnabled = AutomaticSoundLevelingEnabled;
        _audioPreferences.SpeechActivationEnabled = SpeechActivationEnabled;
        _audioPreferences.SpeechActivationThreshold = SpeechActivationThreshold;
        _audioPreferences.MicrophoneGainPercent = MicrophoneVolume;
        _audioPreferences.Save();
        _media?.SetWebRtcSettings(settings);
        _microphoneTest?.SetWebRtcSettings(settings);
        _media?.SetDpdfNetEnabled(DpdfNetEnabled);
        _microphoneTest?.SetDpdfNetEnabled(DpdfNetEnabled);
        _media?.SetDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb);
        _microphoneTest?.SetDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb);
        var gain = (float)(MicrophoneVolume / 100);
        _media?.SetMicrophoneGain(gain);
        _microphoneTest?.SetMicrophoneGain(gain);
        var activation = BuildMicrophoneActivation();
        _media?.SetMicrophoneActivation(activation);
        _microphoneTest?.SetMicrophoneActivation(activation);
        ResetMicrophoneMeasurements();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WebRtcEchoEnabled) or nameof(WebRtcEchoDelay) or nameof(WebRtcGainEnabled)
                or nameof(WebRtcHighPassEnabled) or nameof(WebRtcPreAmpEnabled) or nameof(WebRtcPreAmpGain):
                ApplyWebRtcPreferences();
                break;
            case nameof(IsComfortNoiseEnabled) or nameof(ComfortNoiseVolumePercent):
                SaveComfortNoisePreferences();
                break;
            case nameof(IsOtherApplicationsDuckingEnabled) or nameof(OtherApplicationsVolumePercent):
                SaveOtherApplicationsDuckingPreferences();
                break;
            case nameof(SelectedChannel):
                UpdateCommands();
                break;
            case nameof(MicrophoneMonitorEnabled):
                UpdateMicrophoneMonitoring();
                break;
        }

        base.OnPropertyChanged(e);
    }

    internal void ApplyNoiseSuppressionMode()
    {
        OnPropertyChanged(nameof(DpdfNetEnabled));
        OnPropertyChanged(nameof(WebRtcNoiseEnabled));
        OnPropertyChanged(nameof(DpdfNetStatusText));
        ApplyWebRtcPreferences();
    }

    partial void OnOutputVolumeChanged(double value)
    {
        if (_loadingAudioPreferences) return;
        _audioPreferences.OutputGainPercent = Math.Clamp(value, 0, 200);
        _audioPreferences.Save();
        var gain = (float)(_audioPreferences.OutputGainPercent / 100);
        _media?.SetOutputGain(gain);
        _microphoneTest?.SetOutputGain(gain);
    }

    private float ComfortNoiseGain => IsComfortNoiseEnabled
        ? (float)(DesktopAudioPreferences.NormalizeComfortNoiseVolume(ComfortNoiseVolumePercent) / 100)
        : 0;

    private void SaveComfortNoisePreferences()
    {
        if (_loadingAudioPreferences || _disposed) return;
        _audioPreferences.IsComfortNoiseEnabled = IsComfortNoiseEnabled;
        _audioPreferences.ComfortNoiseVolumePercent = ComfortNoiseVolumePercent;
        _audioPreferences.Save();
        _media?.SetComfortNoiseGain(ComfortNoiseGain);
    }

    private void SaveOtherApplicationsDuckingPreferences()
    {
        if (_loadingAudioPreferences || _disposed) return;
        _audioPreferences.IsOtherApplicationsDuckingEnabled = IsOtherApplicationsDuckingEnabled;
        _audioPreferences.OtherApplicationsVolumePercent = double.IsFinite(OtherApplicationsVolumePercent)
            ? Math.Clamp(OtherApplicationsVolumePercent, 0, 100)
            : 80;
        _audioPreferences.Save();
    }

    private void UpdateMicrophoneMonitoring()
    {
        _microphoneTest?.SetMonitoring(MicrophoneMonitorEnabled, MicrophoneMonitorOriginal);
        if (_updatingMicrophoneMonitor || _disposed) return;
        var version = Interlocked.Read(ref _microphoneTestStopVersion);
        _ = RunAudioSettingsAsync(async () =>
        {
            if (version != Interlocked.Read(ref _microphoneTestStopVersion)) return;
            if (MicrophoneMonitorEnabled)
            {
                if (_microphoneTest is null) await StartMicrophoneTestCoreAsync(version).ConfigureAwait(true);
                if (_microphoneTest is null) ClearMicrophoneMonitorRequest();
            }
            else if (!_microphoneEchoRequested)
            {
                await StopMicrophoneTestCoreAsync().ConfigureAwait(true);
            }
        });
    }

    private void ClearMicrophoneMonitorRequest()
    {
        _updatingMicrophoneMonitor = true;
        try
        {
            MicrophoneMonitorEnabled = false;
        }
        finally
        {
            _updatingMicrophoneMonitor = false;
        }
    }

    /// <summary>Stops the echo probe while preserving monitoring on the sound settings page.</summary>
    private Task StopEchoCheckAsync()
    {
        if (!MicrophoneMonitorEnabled) return StopMicrophoneTestAsync();
        var version = Interlocked.Increment(ref _microphoneTestStopVersion);
        _microphoneEchoRequested = false;
        _microphoneTest?.CancelEchoCheck();
        return RunAudioSettingsAsync(async () =>
        {
            if (version != Interlocked.Read(ref _microphoneTestStopVersion)) return;
            UpdateMicrophoneEchoDiagnostics(_microphoneTest?.EchoDiagnostics.GetSnapshot());
            switch (MicrophoneMonitorEnabled, _microphoneTest is null)
            {
                case (true, true):
                    await StartMicrophoneTestCoreAsync(version).ConfigureAwait(true);
                    break;
                case (false, _):
                    await StopMicrophoneTestCoreAsync().ConfigureAwait(true);
                    break;
            }
        });
    }

    /// <summary>Stops local capture and monitoring when sound settings are hidden, preserving the user's mute/PTT choice.</summary>
    public Task StopMicrophoneTestAsync()
    {
        _outputPreview.Cancel();
        _microphoneEchoRequested = false;
        ClearMicrophoneMonitorRequest();
        Interlocked.Increment(ref _microphoneTestStopVersion);
        _microphoneTest?.Cancel();
        return _microphoneTest is null ? Task.CompletedTask : RunAudioSettingsAsync(StopMicrophoneTestCoreAsync);
    }

    [RelayCommand]
    private Task TestOutputAsync()
    {
        var version = Interlocked.Read(ref _microphoneTestStopVersion);
        return RunAudioSettingsAsync(async () =>
        {
            if (_disposed || version != Interlocked.Read(ref _microphoneTestStopVersion)) return;
            await _outputPreview.PlayAsync(SelectedOutput?.Id,
                (float)(_audioPreferences.OutputGainPercent / 100), _lifetime.Token).ConfigureAwait(true);
        });
    }

    private async Task StartMicrophoneTestCoreAsync(long expectedVersion)
    {
        if (_createMicrophoneTest is null || _disposed ||
            expectedVersion != Interlocked.Read(ref _microphoneTestStopVersion)) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            MicrophoneTestStatus = string.Empty;
            MicrophoneMeter?.Reset();
        });
        MicrophoneTestSession test;
        try
        {
            test = await _createMicrophoneTest(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            _logger.Warning("Local microphone preparation failed: {FailureCode} ({ErrorType})",
                MicrophoneTestException.Classify(error, MicrophoneTestFailureCode.ProcessingUnavailable).Code,
                error.GetType().Name);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetMicrophoneFailure(error, MicrophoneTestFailureCode.ProcessingUnavailable);
                _microphoneEchoRequested = false;
                ClearMicrophoneMonitorRequest();
            });
            return;
        }

        if (expectedVersion != Interlocked.Read(ref _microphoneTestStopVersion) || _lifetime.IsCancellationRequested)
        {
            await test.DisposeAsync().ConfigureAwait(false);
            return;
        }

        _microphoneTest = test;
        _media?.SetMicrophoneTestMuted(true);
        try
        {
            test.SetWebRtcSettings(BuildWebRtcSettings());
            test.SetDpdfNetEnabled(DpdfNetEnabled);
            test.SetDpdfNetAttenuationLimit(DpdfNetAttenuationLimitDb);
            test.SetMicrophoneGain((float)(MicrophoneVolume / 100));
            test.SetOutputGain((float)(OutputVolume / 100));
            test.SetMicrophoneActivation(BuildMicrophoneActivation());
            test.SetMonitoring(MicrophoneMonitorEnabled, MicrophoneMonitorOriginal);
            await test.StartAsync(SelectedMicrophone?.Id ?? _audioPreferences.InputId,
                    SelectedOutput?.Id is null or "default" ? null : SelectedOutput.Id, _lifetime.Token)
                .ConfigureAwait(false);
            if (expectedVersion != Interlocked.Read(ref _microphoneTestStopVersion))
            {
                await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                EnsureMicrophoneMeter();
                var timer = _microphoneTestTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                timer.Tick -= OnMicrophoneTestTick;
                timer.Tick += OnMicrophoneTestTick;
                IsLocalMicrophoneRunning = true;
                timer.Start();
            });
        }
        catch (OperationCanceledException)
        {
            await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetMicrophoneFailure(error);
                _microphoneEchoRequested = false;
                ClearMicrophoneMonitorRequest();
            });
            _logger.Warning("Microphone check failed: {FailureCode} ({ErrorType})",
                MicrophoneTestException.Classify(error).Code, error.GetType().Name);
            await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
        }
    }

    private void OnMicrophoneTestTick(object? sender, EventArgs args)
    {
        var test = _microphoneTest;
        if (test is null) return;
        MicrophoneInputLevel = test.InputLevel;
        MicrophoneOutputLevel = test.OutputLevel;
        MicrophoneMeter?.Update(test);
        var activationState = test.SpeechActivationState;
        if (_lastMicrophoneSpeechState != activationState)
        {
            _lastMicrophoneSpeechState = activationState;
            if (SpeechActivationEnabled && !PushToTalk) OnPropertyChanged(nameof(SpeechActivationStatusText));
        }

        if (_microphoneEchoRequested)
        {
            var echo = test.EchoDiagnostics.GetSnapshot();
            var now = Stopwatch.GetTimestamp();
            if (_lastMicrophoneEchoStage != echo.Stage || _lastMicrophoneEchoUpdate is not { } last ||
                Stopwatch.GetElapsedTime(last, now) >= MicrophoneEchoInterval)
            {
                _lastMicrophoneEchoUpdate = now;
                _lastMicrophoneEchoStage = echo.Stage;
                UpdateMicrophoneEchoDiagnostics(echo);
            }
        }

        if (_microphoneTestNoiseState != test.NoiseSuppressionState)
        {
            _microphoneTestNoiseState = test.NoiseSuppressionState;
            OnPropertyChanged(nameof(DpdfNetStatusText));
        }

        if (_microphoneEchoRequested && HasMicrophoneEchoResult)
        {
            _microphoneEchoRequested = false;
            if (!MicrophoneMonitorEnabled)
            {
                _ = RunAudioSettingsAsync(() => StopIdleMicrophoneTestCoreAsync(test));
                return;
            }
        }

        if (test.IsRunning) return;
        if (test.Failure is { } failure) SetMicrophoneFailure(failure);
        if (test.Failure is { } error)
            _logger.Warning("Microphone check ended: {FailureCode} ({ErrorType})",
                MicrophoneTestException.Classify(error).Code, error.GetType().Name);
        _microphoneTestTimer?.Stop();
        _ = StopMicrophoneTestAsync();
    }

    private async Task StopMicrophoneTestCoreAsync()
    {
        var test = _microphoneTest;
        _microphoneTest = null;
        try
        {
            if (test is not null) await test.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _logger.Warning("Microphone check cleanup failed: {ErrorType}", error.GetType().Name);
        }
        finally
        {
            _media?.SetMicrophoneTestMuted(false);
            if (!_disposed)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    StopMicrophoneTestTimer();
                    IsLocalMicrophoneRunning = false;
                    MicrophoneInputLevel = 0;
                    MicrophoneOutputLevel = 0;
                    MicrophoneMeter?.Reset();
                    if (IsMicrophoneEchoRunning) UpdateMicrophoneEchoDiagnostics(null);
                    OnPropertyChanged(nameof(DpdfNetStatusText));
                    OnPropertyChanged(nameof(SpeechActivationStatusText));
                });
        }
    }

    private void StopMicrophoneTestTimer()
    {
        _lastMicrophoneEchoUpdate = null;
        _lastMicrophoneSpeechState = null;
        _lastMicrophoneEchoStage = null;
        if (_microphoneTestTimer is not { } timer) return;
        _microphoneTestTimer = null;
        timer.Stop();
        timer.Tick -= OnMicrophoneTestTick;
    }
}
