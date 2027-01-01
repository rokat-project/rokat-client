using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Media.Input;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Assigns a hold-to-talk binding while keeping the microphone gate closed during capture.</summary>
public sealed partial class VoiceViewModel
{
    private volatile bool _isAssigningPushToTalkKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PushToTalkKeyCaptureHint))]
    private partial bool UnsupportedPushToTalkKey { get; set; }

    public bool IsAssigningPushToTalkKey => _isAssigningPushToTalkKey;

    public TextValue PushToTalkKeyButtonLabel => IsAssigningPushToTalkKey
        ? TextValue.Resource("VoiceAwaitKey")
        : TextValue.Join(" + ", PushToTalkKeys.Select(FormatPushToTalkKey));

    public TextValue PushToTalkKeyCaptureHint => IsAssigningPushToTalkKey
        ? TextValue.Resource(UnsupportedPushToTalkKey ? "VoiceUnsupportedKey" : "VoiceAwaitKeyHint")
        : string.Empty;

    public async Task BeginPushToTalkKeyAssignmentAsync()
    {
        if (_disposed || !PushToTalk || IsAssigningPushToTalkKey) return;
        _isAssigningPushToTalkKey = true;
        UnsupportedPushToTalkKey = false;
        RefreshPushToTalkAssignment();
        await ConfigureHotkeyAsync();
    }

    public void CompletePushToTalkKeyAssignment(GlobalHotkeyKey[] keys)
    {
        if (_disposed || !IsAssigningPushToTalkKey || keys.Length == 0 || keys.Any(key => !Enum.IsDefined(key))) return;
        PushToTalkKeys = [.. keys.Distinct()];
        CancelPushToTalkKeyAssignment();
    }

    public void ReportUnsupportedPushToTalkKey()
    {
        if (!IsAssigningPushToTalkKey) return;
        UnsupportedPushToTalkKey = true;
    }

    public void CancelPushToTalkKeyAssignment()
    {
        if (!IsAssigningPushToTalkKey) return;
        _isAssigningPushToTalkKey = false;
        UnsupportedPushToTalkKey = false;
        RefreshPushToTalkAssignment();
        if (!_disposed) _ = ConfigureHotkeyAsync();
    }

    private void RefreshPushToTalkAssignment()
    {
        OnPropertyChanged(nameof(IsAssigningPushToTalkKey));
        OnPropertyChanged(nameof(PushToTalkKeyButtonLabel));
        OnPropertyChanged(nameof(PushToTalkKeyCaptureHint));
    }

    private static TextValue FormatPushToTalkKey(GlobalHotkeyKey key)
    {
        return key switch
        {
            >= GlobalHotkeyKey.Digit0 and <= GlobalHotkeyKey.Digit9 =>
                ((int)key - (int)GlobalHotkeyKey.Digit0).ToString(),
            >= GlobalHotkeyKey.NumPad0 and <= GlobalHotkeyKey.NumPad9 => "Num " +
                                                                         ((int)key - (int)GlobalHotkeyKey.NumPad0),
            GlobalHotkeyKey.LeftControl => TextValue.Format(TextValue.Resource("VoiceKeyLeft"), "Ctrl"),
            GlobalHotkeyKey.RightControl => TextValue.Format(TextValue.Resource("VoiceKeyRight"), "Ctrl"),
            GlobalHotkeyKey.LeftShift => TextValue.Format(TextValue.Resource("VoiceKeyLeft"), "Shift"),
            GlobalHotkeyKey.RightShift => TextValue.Format(TextValue.Resource("VoiceKeyRight"), "Shift"),
            GlobalHotkeyKey.LeftAlt => TextValue.Format(TextValue.Resource("VoiceKeyLeft"), "Alt"),
            GlobalHotkeyKey.RightAlt => TextValue.Format(TextValue.Resource("VoiceKeyRight"), "Alt"),
            GlobalHotkeyKey.ArrowLeft => "←",
            GlobalHotkeyKey.ArrowRight => "→",
            GlobalHotkeyKey.ArrowUp => "↑",
            GlobalHotkeyKey.ArrowDown => "↓",
            GlobalHotkeyKey.Space => TextValue.Resource("VoiceKeySpace"),
            GlobalHotkeyKey.PageUp => "Page Up",
            GlobalHotkeyKey.PageDown => "Page Down",
            GlobalHotkeyKey.CapsLock => "Caps Lock",
            GlobalHotkeyKey.NumLock => "Num Lock",
            GlobalHotkeyKey.ScrollLock => "Scroll Lock",
            GlobalHotkeyKey.PrintScreen => "Print Screen",
            GlobalHotkeyKey.NumPadAdd => "Num +",
            GlobalHotkeyKey.NumPadSubtract => "Num −",
            GlobalHotkeyKey.NumPadMultiply => "Num *",
            GlobalHotkeyKey.NumPadDivide => "Num /",
            GlobalHotkeyKey.NumPadDecimal => "Num .",
            GlobalHotkeyKey.Backquote => "`",
            GlobalHotkeyKey.Backslash => "\\",
            GlobalHotkeyKey.BracketLeft => "[",
            GlobalHotkeyKey.BracketRight => "]",
            GlobalHotkeyKey.Comma => ",",
            GlobalHotkeyKey.Equal => "=",
            GlobalHotkeyKey.Minus => "−",
            GlobalHotkeyKey.Period => ".",
            GlobalHotkeyKey.Quote => "'",
            GlobalHotkeyKey.Semicolon => ";",
            GlobalHotkeyKey.Slash => "/",
            GlobalHotkeyKey.MouseRight => TextValue.Resource("VoiceMouseRight"),
            GlobalHotkeyKey.MouseMiddle => TextValue.Resource("VoiceMouseMiddle"),
            GlobalHotkeyKey.MouseX1 => TextValue.Format(TextValue.Resource("VoiceMouseSide"), 1),
            GlobalHotkeyKey.MouseX2 => TextValue.Format(TextValue.Resource("VoiceMouseSide"), 2),
            _ => key.ToString()
        };
    }
}
