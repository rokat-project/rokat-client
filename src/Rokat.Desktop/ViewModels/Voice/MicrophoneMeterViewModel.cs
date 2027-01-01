using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Exposes the current peak and clipping indicators for both microphone signals.</summary>
public sealed partial class MicrophoneMeterViewModel : ObservableObject
{
    [ObservableProperty] public partial double MicrophoneInputPeakLevel { get; set; }
    [ObservableProperty] public partial double MicrophoneOutputPeakLevel { get; set; }
    [ObservableProperty] public partial bool MicrophoneInputClipped { get; set; }
    [ObservableProperty] public partial bool MicrophoneOutputClipped { get; set; }

    internal void Reset()
    {
        MicrophoneInputPeakLevel = MicrophoneOutputPeakLevel = 0;
        MicrophoneInputClipped = MicrophoneOutputClipped = false;
    }

    internal void Update(MicrophoneTestSession test)
    {
        MicrophoneInputPeakLevel = test.InputPeakLevel;
        MicrophoneOutputPeakLevel = test.OutputPeakLevel;
        MicrophoneInputClipped = test.InputClipped;
        MicrophoneOutputClipped = test.OutputClipped;
    }
}
