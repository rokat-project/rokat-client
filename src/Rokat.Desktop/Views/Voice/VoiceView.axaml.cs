using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Media.Input;
using Serilog;

namespace Rokat.Desktop.Views.Voice;

/// <summary>Displays voice controls without owning or stopping the media session when hidden.</summary>
public sealed partial class VoiceView : UserControl
{
    private ViewModels.Voice.VoiceViewModel? _assignmentModel;
    private readonly HashSet<GlobalHotkeyKey> _pendingKeys = [];
    private readonly HashSet<GlobalHotkeyKey> _releasingKeys = [];
    private IPointer? _pendingPointer;
    private Window? _window;
    private EchoCheckWindow? _echoCheckWindow;

    public VoiceView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnCaptureKeyUp, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnCaptureMouseTransition, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnCaptureMouseTransition, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnCaptureMouseTransition, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, OnCapturePointerLost, RoutingStrategies.Direct);
        DataContextChanged += (_, _) =>
        {
            CancelAssignment();
            _echoCheckWindow?.Close();
        };
        PushToTalkKeyButton.LostFocus += (_, _) => CancelAssignment();
    }

    private void OnLoaded(object? sender, RoutedEventArgs args)
    {
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null) _window.Deactivated += OnWindowDeactivated;
        if (DataContext is not ViewModels.Voice.VoiceViewModel voice) return;

        voice.EnsureMicrophoneMeter();
        _ = voice.LoadDevicesAsync();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs args)
    {
        CancelAssignment();
        if (_window is not null) _window.Deactivated -= OnWindowDeactivated;
        _window = null;
        if (_echoCheckWindow is { } check) check.Close();
        else if (DataContext is ViewModels.Voice.VoiceViewModel voice) _ = voice.StopMicrophoneTestAsync();
    }

    private void OnOpenEchoCheck(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(ShowEchoCheckAsync());

    private async Task ShowEchoCheckAsync()
    {
        if (_echoCheckWindow is { } current)
        {
            current.Activate();
            return;
        }

        if (DataContext is not ViewModels.Voice.VoiceViewModel voice ||
            TopLevel.GetTopLevel(this) is not Window { IsVisible: true } owner) return;
        CancelAssignment();
        EchoCheckWindow? check = null;
        ViewModels.Voice.MicrophoneEchoViewModel? echo = null;
        Task? cleanup = null;

        try
        {
            check = new EchoCheckWindow();
            echo = voice.OpenEchoCheck();
            check.DataContext = echo;
            _echoCheckWindow = check;
            check.Closed += (_, _) => cleanup = CompleteEchoCheckAsync(echo);
            await check.ShowDialog(owner);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Log.Logger.WriteSafeFailure(error, "ShowEchoCheck");
            if (cleanup is null) check?.Close();
        }
        finally
        {
            try
            {
                if (echo is not null) await (cleanup ?? CompleteEchoCheckAsync(echo));
            }
            finally
            {
                _echoCheckWindow = null;
            }
        }
        return;

        Task CompleteEchoCheckAsync(ViewModels.Voice.MicrophoneEchoViewModel model)
        {
            // Preserve the settings monitor only while this same voice settings page stays open.
            var keepSettingsMonitor = ReferenceEquals(DataContext, voice) && _window is not null;
            return voice.CompleteEchoCheckAsync(model, keepSettingsMonitor);
        }
    }

    private void OnAssignPushToTalkKey(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(AssignPushToTalkKeyAsync());

    private async Task AssignPushToTalkKeyAsync()
    {
        if (DataContext is not ViewModels.Voice.VoiceViewModel { PushToTalk: true } voice) return;
        CancelAssignment();
        PushToTalkKeyButton.Focus();
        _assignmentModel = voice;
        await voice.BeginPushToTalkKeyAssignmentAsync();
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs args)
    {
        if (_assignmentModel is not { IsAssigningPushToTalkKey: true } voice)
        {
            if (_releasingKeys.Count > 0 && TryGetHotkey(args, out var held) && _releasingKeys.Contains(held))
                args.Handled = true;
            return;
        }
        args.Handled = true;
        if (args.Key == Key.Escape)
        {
            CancelAssignment();
            return;
        }

        if (TryGetHotkey(args, out var key)) _pendingKeys.Add(key);
        else voice.ReportUnsupportedPushToTalkKey();
    }

    private void OnCaptureKeyUp(object? sender, KeyEventArgs args)
    {
        if (_assignmentModel is not { IsAssigningPushToTalkKey: true } voice)
        {
            if (_releasingKeys.Count > 0 && TryGetHotkey(args, out var held) && _releasingKeys.Remove(held))
                args.Handled = true;
            return;
        }
        args.Handled = true;
        if (!TryGetHotkey(args, out var released) || !_pendingKeys.Contains(released)) return;
        CompleteAssignment(voice, released);
    }

    private void OnCaptureMouseTransition(object? sender, PointerEventArgs args)
    {
        if (args.Pointer.Type != PointerType.Mouse ||
            _assignmentModel is not { IsAssigningPushToTalkKey: true } && _releasingKeys.Count == 0)
            return;

        // Avalonia routes intermediate mouse-button presses and releases as pointer moves.
        var transition = args.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (GetMouseHotkey(transition.GetMouseButton()) is not { } key) return;
        var pressed = transition is PointerUpdateKind.RightButtonPressed or PointerUpdateKind.MiddleButtonPressed or
            PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed;
        if (_assignmentModel is not { IsAssigningPushToTalkKey: true } voice)
        {
            if (!pressed && _releasingKeys.Remove(key)) args.Handled = true;
            return;
        }

        args.Handled = true;
        if (pressed)
        {
            _pendingKeys.Add(key);
            _pendingPointer = args.Pointer;
        }
        else if (_pendingPointer == args.Pointer && _pendingKeys.Contains(key))
            CompleteAssignment(voice, key);
    }

    private void OnCapturePointerLost(object? sender, PointerCaptureLostEventArgs args)
    {
        if (_pendingPointer != args.Pointer) return;
        _pendingPointer = null;
        _pendingKeys.Clear();
    }

    private static GlobalHotkeyKey? GetMouseHotkey(MouseButton button)
    {
        return button switch
        {
            MouseButton.Right => GlobalHotkeyKey.MouseRight,
            MouseButton.Middle => GlobalHotkeyKey.MouseMiddle,
            MouseButton.XButton1 => GlobalHotkeyKey.MouseX1,
            MouseButton.XButton2 => GlobalHotkeyKey.MouseX2,
            _ => null
        };
    }

    private static bool TryGetHotkey(KeyEventArgs args, out GlobalHotkeyKey key)
    {
        // Use the physical key so switching between Russian and English keeps the same hold key.
        var name = args.PhysicalKey == PhysicalKey.None ? args.Key.ToString() : args.PhysicalKey.ToString();
        name = name switch
        {
            "ControlLeft" => "LeftControl",
            "ControlRight" => "RightControl",
            "ShiftLeft" => "LeftShift",
            "ShiftRight" => "RightShift",
            "AltLeft" => "LeftAlt",
            "AltRight" => "RightAlt",
            "LeftCtrl" => "LeftControl",
            "RightCtrl" => "RightControl",
            "Left" => "ArrowLeft",
            "Right" => "ArrowRight",
            "Up" => "ArrowUp",
            "Down" => "ArrowDown",
            "Return" or "NumPadEnter" => "Enter",
            ['D', var digit] when char.IsDigit(digit) => "Digit" + digit,
            _ => name
        };
        return Enum.TryParse(name, out key) && Enum.IsDefined(key);
    }

    private void OnWindowDeactivated(object? sender, EventArgs args)
    {
        CancelAssignment();
    }

    private void CancelAssignment()
    {
        _assignmentModel?.CancelPushToTalkKeyAssignment();
        _releasingKeys.Clear();
        ResetAssignmentCapture();
    }

    private void CompleteAssignment(ViewModels.Voice.VoiceViewModel voice, GlobalHotkeyKey released)
    {
        var keys = _pendingKeys.ToArray();
        _releasingKeys.UnionWith(_pendingKeys);
        _releasingKeys.Remove(released);
        ResetAssignmentCapture();
        voice.CompletePushToTalkKeyAssignment(keys);
    }

    private void ResetAssignmentCapture()
    {
        _assignmentModel = null;
        _pendingKeys.Clear();
        _pendingPointer = null;
    }
}
