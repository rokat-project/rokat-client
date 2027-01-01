using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Voice;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Discovers audio devices and applies the selected microphone and output.</summary>
public sealed partial class VoiceViewModel
{
    private Task? _deviceRefreshTask;

    /// <summary>Loads the current input and output devices when a device selector is opened.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    internal Task LoadDevicesAsync()
    {
        return _deviceRefreshTask is { IsCompleted: false } pending
            ? pending
            : _deviceRefreshTask = RunAudioSettingsAsync(() => RefreshDevicesAsync());
    }

    private async Task RefreshDevicesAsync(bool applyAfterRefresh = false)
    {
        var media = await GetMediaAsync().ConfigureAwait(false);
        var devices = await media.GetDevicesAsync(_lifetime.Token).ConfigureAwait(false);
        var inputChanged = false;
        var outputChanged = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var input = _audioPreferences.InputId;
            var output = _audioPreferences.OutputId;
            var previousInput = SelectedMicrophone?.Id;
            var previousOutput = SelectedOutput?.Id;
            _refreshingDevices = true;
            try
            {
                Microphones.Clear();
                Outputs.Clear();
                Microphones.Add(AudioDeviceChoice.SystemDevice(devices.Microphones));
                Outputs.Add(AudioDeviceChoice.SystemDevice(devices.Outputs));
                foreach (var device in AudioDeviceChoice.FromSources(devices.Microphones)) Microphones.Add(device);
                foreach (var device in AudioDeviceChoice.FromSources(devices.Outputs)) Outputs.Add(device);
                SelectedMicrophone = Microphones.FirstOrDefault(item => AudioDeviceIdentity.Matches(item.Id, input))
                                     ?? Microphones[0];
                var outputChoice = Outputs.FirstOrDefault(item => AudioDeviceIdentity.Matches(item.Id, output));
                if (outputChoice is null)
                {
                    outputChoice = new AudioDeviceChoice(output, TextValue.Resource("VoiceSelectedOutputUnavailable"));
                    Outputs.Add(outputChoice);
                }

                SelectedOutput = outputChoice;
                inputChanged = SelectedMicrophone.Id != previousInput;
                outputChanged = SelectedOutput.Id != previousOutput ||
                                (outputChoice.Id != "default" && !devices.Outputs.Any(device =>
                                    AudioDeviceIdentity.Matches(device.Id, outputChoice.Id)));
            }
            finally
            {
                _refreshingDevices = false;
            }
        });
        if (inputChanged || outputChanged || applyAfterRefresh)
            await ApplyDevicesAsync(inputChanged || applyAfterRefresh, outputChanged || applyAfterRefresh,
                refreshDefaultMicrophone: applyAfterRefresh).ConfigureAwait(false);
    }

    private async Task ApplyDevicesAsync(bool applyInput, bool applyOutput, bool refreshDefaultMicrophone = false)
    {
        var restartTest = _microphoneTest is not null;
        var testVersion = Interlocked.Read(ref _microphoneTestStopVersion);
        if (restartTest) await StopMicrophoneTestCoreAsync().ConfigureAwait(false);
        if (_media is { } media)
        {
            var inputId = SelectedMicrophone?.Id ?? "default";
            var outputId = SelectedOutput?.Id is null or "default" ? null : SelectedOutput.Id;
            switch (applyInput, applyOutput)
            {
                case (true, true):
                    await media.SwitchDevicesAsync(inputId, outputId, refreshDefaultMicrophone, _lifetime.Token)
                        .ConfigureAwait(false);
                    break;
                case (true, false):
                    await media.SwitchMicrophoneAsync(inputId, _lifetime.Token).ConfigureAwait(false);
                    break;
                case (false, true):
                    await media.SwitchOutputDeviceAsync(outputId, _lifetime.Token).ConfigureAwait(false);
                    break;
            }
        }
        if (restartTest) await StartMicrophoneTestCoreAsync(testVersion).ConfigureAwait(false);
    }

    partial void OnSelectedMicrophoneChanged(AudioDeviceChoice? value)
    {
        if (!_refreshingDevices && value is not null)
        {
            _audioPreferences.InputId = value.Id;
            _audioPreferences.Save();
        }

        QueueDeviceApply(applyInput: true);
    }

    partial void OnSelectedOutputChanged(AudioDeviceChoice? value)
    {
        _outputPreview.Cancel();
        if (!_refreshingDevices && value is not null)
        {
            _audioPreferences.OutputId = value.Id;
            _audioPreferences.Save();
        }

        QueueDeviceApply(applyInput: false);
    }

    private void QueueDeviceApply(bool applyInput)
    {
        if (_disposed || _refreshingDevices) return;
        _ = RunAudioSettingsAsync(() => ApplyDevicesAsync(applyInput, applyOutput: !applyInput));
    }
}
