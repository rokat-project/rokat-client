using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Rokat.Media.Input;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Rokat.Platform.Windows.Input;

/// <summary>Observes a user-selected hold binding on a dedicated Windows hook thread, independently of desktop windows.</summary>
public sealed class WindowsGlobalHotkeyService : IGlobalHotkeyService
{
    private const uint ReleasePollIntervalMilliseconds = 10;

    private readonly ConcurrentQueue<Configuration> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly Lock _notificationGate = new();
    private readonly Lock _disposeGate = new();

    private readonly Channel<State> _notifications = Channel.CreateUnbounded<State>(new UnboundedChannelOptions
    { SingleReader = true, AllowSynchronousContinuations = false });

    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HOOKPROC _procedure;
    private readonly Task _notificationTask;
    private static readonly IReadOnlyList<GlobalHotkeyKey> DefaultKeys = Array.AsReadOnly([GlobalHotkeyKey.F8]);
    private State _state = new(0, 0, DefaultKeys, false, false, null);
    private Task? _disposeTask;
    private long _revision;
    private long _inputRevision;

    private int _disposed, _stopping;

    // These fields belong exclusively to the hook thread.
    private HHOOK _keyboardHook, _mouseHook;
    private long _activeRevision, _lastPressAt;
    private IReadOnlyList<GlobalHotkeyKey> _keys = DefaultKeys;
    private readonly HashSet<GlobalHotkeyKey> _heldInputs = [];
    private bool _enabled, _pressed, _awaitingRelease;

    public WindowsGlobalHotkeyService()
    {
        _procedure = ProcessInput;
        _notificationTask = Task.Run(DeliverNotificationsAsync);
        var thread = new Thread(Run) { IsBackground = true, Name = "Rokat push-to-talk input" };
        thread.Start();
    }

    public GlobalHotkeyKey Key => Volatile.Read(ref _state).Keys[0];
    public IReadOnlyList<GlobalHotkeyKey> Keys => Volatile.Read(ref _state).Keys;
    public bool IsEnabled => Volatile.Read(ref _state).IsEnabled;
    public bool IsPressed => Volatile.Read(ref _state).IsPressed;
    public Exception? Failure => Volatile.Read(ref _state).Failure;

    public PushToTalkLatchSnapshot Current
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return new PushToTalkLatchSnapshot(state.InputRevision, state.Revision, state.Keys[0], state.IsEnabled,
                state.IsPressed, state.Failure, state.Keys);
        }
    }

    public event EventHandler<GlobalHotkeyStateChangedEventArgs>? StateChanged;

    public async Task ConfigureAsync(GlobalHotkeyKey key, bool enabled, CancellationToken cancellationToken = default)
        => await ConfigureAsync([key], enabled, cancellationToken).ConfigureAwait(false);

    public async Task ConfigureAsync(IReadOnlyList<GlobalHotkeyKey> keys, bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) throw new ArgumentException("At least one input is required.", nameof(keys));
        var binding = Array.AsReadOnly([.. keys.Distinct()]);
        foreach (var key in binding) _ = GetVirtualKey(key);
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Configuration command;
            lock (_notificationGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_finished.Task.IsCompleted)
                    throw new InvalidOperationException("The global hotkey worker has stopped.", Failure);
                cancellationToken.ThrowIfCancellationRequested();
                var revision = Interlocked.Increment(ref _revision);
                // Invalidate deferred presses before changing or disabling the native observation.
                ReplaceState(new State(revision, Interlocked.Increment(ref _inputRevision), binding, false, false, null));
                command = new Configuration(revision, binding, enabled,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), cancellationToken);
                _commands.Enqueue(command);
                _wake.Set();
            }

            await command.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        lock (_notificationGate)
        {
            Volatile.Write(ref _disposed, 1);
            var previous = Volatile.Read(ref _state);
            ReplaceState(new State(Interlocked.Increment(ref _revision),
                Interlocked.Increment(ref _inputRevision), previous.Keys, false, false, previous.Failure));
        }

        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _stopping, 1);
            _wake.Set();
            await _finished.Task.ConfigureAwait(false);
            await _notificationTask.ConfigureAwait(false);
            _wake.Dispose();
        }
        finally
        {
            _operations.Release();
        }
    }

    private unsafe void Run()
    {
        Exception? failure = null;
        try
        {
            // DisposeCoreAsync waits for the hook thread before disposing the event.
            var wakeHandle = new HANDLE(_wake.SafeWaitHandle.DangerousGetHandle());
            var lastReleasePoll = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref _stopping) == 0)
            {
                while (_commands.TryDequeue(out var command)) ApplyConfiguration(command);
                // PeekMessage also dispatches the sent messages used by the low-level hooks.
                // Keeping subscribers off this thread prevents LowLevelHooksTimeout removal.
                while (PInvoke.PeekMessage(out var message, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
                {
                    if (message.message == PInvoke.WM_QUIT)
                    {
                        Volatile.Write(ref _stopping, 1);
                        break;
                    }

                    PInvoke.TranslateMessage(in message);
                    PInvoke.DispatchMessage(in message);
                }

                if (Stopwatch.GetElapsedTime(lastReleasePoll).TotalMilliseconds >= ReleasePollIntervalMilliseconds)
                {
                    RecoverRelease();
                    lastReleasePoll = Stopwatch.GetTimestamp();
                }

                // Wake for sent hook callbacks so unrelated mouse input can continue immediately.
                if (PInvoke.MsgWaitForMultipleObjectsEx(1, &wakeHandle, ReleasePollIntervalMilliseconds,
                        QUEUE_STATUS_FLAGS.QS_ALLINPUT, MSG_WAIT_FOR_MULTIPLE_OBJECTS_EX_FLAGS.MWMO_INPUTAVAILABLE) ==
                    WAIT_EVENT.WAIT_FAILED)
                    throw NativeFailure("Windows could not wait for push-to-talk input.");
            }
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            _enabled = false;
            _pressed = false;
            _heldInputs.Clear();
            try
            {
                RemoveHooks();
            }
            catch (Exception error)
            {
                failure ??= error;
            }

            lock (_notificationGate)
            {
                var previous = Volatile.Read(ref _state);
                ReplaceState(new State(Interlocked.Increment(ref _revision),
                    Interlocked.Increment(ref _inputRevision), previous.Keys, false, false,
                    failure ?? previous.Failure));
                // Mark the worker stopped before configurations can enqueue more work.
                _finished.TrySetResult();
                while (_commands.TryDequeue(out var pending))
                    pending.Completion.TrySetException(failure ??
                                                       new ObjectDisposedException(nameof(WindowsGlobalHotkeyService)));
                _notifications.Writer.TryComplete();
            }
        }
    }

    private unsafe void ApplyConfiguration(Configuration command)
    {
        try
        {
            _enabled = false;
            _pressed = false;
            _heldInputs.Clear();
            RemoveHooks();
            command.Cancellation.ThrowIfCancellationRequested();
            if (command.Revision != Volatile.Read(ref _revision))
                throw new OperationCanceledException("The hotkey configuration was replaced.");
            _keys = command.Keys;
            _activeRevision = command.Revision;
            _awaitingRelease = false;
            if (command.Enabled)
            {
                // GetModuleHandle borrows the executable module. Use the raw
                // typed overload so no FreeLibrary owner is introduced. The hook
                // is removed on this thread with its BOOL failure checked.
                var module = new HINSTANCE(PInvoke.GetModuleHandle(default(PCWSTR)).Value);
                if (_keys.Any(IsMouseButton))
                {
                    _mouseHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_MOUSE_LL, _procedure, module, 0);
                    if (_mouseHook.IsNull) throw NativeFailure("Windows could not observe the push-to-talk mouse binding.");
                }
                if (_keys.Any(key => !IsMouseButton(key)))
                {
                    _keyboardHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _procedure, module, 0);
                    if (_keyboardHook.IsNull) throw NativeFailure("Windows could not observe the push-to-talk keyboard binding.");
                }
                foreach (var key in _keys)
                    if (IsInputPressed(key)) _heldInputs.Add(key);
                _awaitingRelease = _heldInputs.Count > 0;
                _enabled = true;
            }

            command.Cancellation.ThrowIfCancellationRequested();
            PublishState(null);
            command.Completion.TrySetResult();
        }
        catch (Exception error)
        {
            _enabled = false;
            _pressed = false;
            try
            {
                RemoveHooks();
            }
            catch (Exception cleanup)
            {
                error = new AggregateException(error, cleanup);
            }

            PublishState(error is OperationCanceledException ? null : error, command.Revision, command.Keys);
            if (error is OperationCanceledException) command.Completion.TrySetCanceled();
            else command.Completion.TrySetException(error);
        }
    }

    private LRESULT ProcessInput(int code, WPARAM message, LPARAM data)
    {
        if (code >= 0) ProcessTransition(message.Value, data.Value);
        return PInvoke.CallNextHookEx(IsMouseMessage(message.Value) ? _mouseHook : _keyboardHook,
            code, message, data);
    }

    private void ProcessTransition(nuint message, nint data)
    {
        if (!_enabled || _activeRevision != Volatile.Read(ref _revision)) return;
        var transition = ReadMouseTransition(message, data) ?? ReadKeyboardTransition(message, data);
        if (transition is { } input) UpdateInputState(input.Key, input.Pressed);
    }

    private (GlobalHotkeyKey Key, bool Pressed)? ReadKeyboardTransition(nuint message, nint data)
    {
        if (message is not (PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN or PInvoke.WM_KEYUP or PInvoke.WM_SYSKEYUP))
            return null;

        var input = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(data);
        // Compare virtual keys against the current binding without translating them to text.
        if ((input.flags & (KBDLLHOOKSTRUCT_FLAGS.LLKHF_INJECTED |
                            KBDLLHOOKSTRUCT_FLAGS.LLKHF_LOWER_IL_INJECTED)) != 0)
            return null;
        // This hook runs for every system keystroke. Avoid allocating an enumerator.
        for (int index = 0, count = _keys.Count; index < count; index++)
        {
            var key = _keys[index];
            if (!IsMouseButton(key) && GetVirtualKey(key) == input.vkCode)
                return (key, message is PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN);
        }
        return null;
    }

    private (GlobalHotkeyKey Key, bool Pressed)? ReadMouseTransition(nuint message, nint data)
    {
        var isPressed = message is PInvoke.WM_RBUTTONDOWN or PInvoke.WM_MBUTTONDOWN or PInvoke.WM_XBUTTONDOWN;
        var isReleased = message is PInvoke.WM_RBUTTONUP or PInvoke.WM_MBUTTONUP or PInvoke.WM_XBUTTONUP;
        if (!isPressed && !isReleased) return null;

        var input = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data);
        if ((input.flags & (PInvoke.LLMHF_INJECTED | PInvoke.LLMHF_LOWER_IL_INJECTED)) != 0) return null;

        var buttonData = input.mouseData >> 16;
        var key = buttonData switch
        {
            _ when message is PInvoke.WM_RBUTTONDOWN or PInvoke.WM_RBUTTONUP => GlobalHotkeyKey.MouseRight,
            _ when message is PInvoke.WM_MBUTTONDOWN or PInvoke.WM_MBUTTONUP => GlobalHotkeyKey.MouseMiddle,
            PInvoke.XBUTTON1 => GlobalHotkeyKey.MouseX1,
            PInvoke.XBUTTON2 => GlobalHotkeyKey.MouseX2,
            _ => (GlobalHotkeyKey?)null
        };
        return key is { } selected && _keys.Contains(selected) ? (selected, isPressed) : null;
    }

    private void UpdateInputState(GlobalHotkeyKey key, bool isPressed)
    {
        if (isPressed)
        {
            if (_heldInputs.Add(key)) _lastPressAt = Stopwatch.GetTimestamp();
        }
        else _heldInputs.Remove(key);
        if (_awaitingRelease)
        {
            if (_heldInputs.Count != 0) return;
            _awaitingRelease = false;
        }
        var chordPressed = _heldInputs.Count == _keys.Count;
        if (_pressed == chordPressed) return;
        _pressed = chordPressed;
        PublishState(null);
    }

    private void RecoverRelease()
    {
        if (!_enabled || _heldInputs.Count == 0) return;
        // Low-level callbacks run before Windows updates the asynchronous key state.
        // Poll outside the callback, with a grace period, and use it only to CLOSE the gate.
        if (Stopwatch.GetElapsedTime(_lastPressAt) < TimeSpan.FromMilliseconds(50)) return;
        _heldInputs.RemoveWhere(static key => !IsInputPressed(key));
        if (_awaitingRelease)
        {
            if (_heldInputs.Count == 0) _awaitingRelease = false;
            return;
        }
        if (!_pressed || _heldInputs.Count == _keys.Count) return;
        _pressed = false;
        PublishState(null);
    }

    private void PublishState(Exception? failure, long? revision = null, IReadOnlyList<GlobalHotkeyKey>? keys = null)
    {
        var activeRevision = revision ?? _activeRevision;
        while (true)
        {
            var previous = Volatile.Read(ref _state);
            if (previous.Revision != activeRevision) return;
            var next = new State(activeRevision, Interlocked.Increment(ref _inputRevision), keys ?? _keys, _enabled,
                _pressed, failure);
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _state, next, previous), previous)) continue;

            _notifications.Writer.TryWrite(next);
            return;
        }
    }

    private void ReplaceState(State state)
    {
        Volatile.Write(ref _state, state);
        _notifications.Writer.TryWrite(state);
    }

    private async Task DeliverNotificationsAsync()
    {
        await foreach (var state in _notifications.Reader.ReadAllAsync().ConfigureAwait(false))
            lock (_notificationGate)
            {
                if (!ReferenceEquals(state, Volatile.Read(ref _state))) continue;
                if (StateChanged is not { } handlers) continue;
                foreach (EventHandler<GlobalHotkeyStateChangedEventArgs> handler in handlers.GetInvocationList())
                    try
                    {
                        handler(this, state);
                    }
                    catch (Exception error)
                    {
                        Debug.WriteLine($"Global hotkey notification failed: {error}");
                    }
            }
    }

    private void RemoveHooks()
    {
        Exception? failure = null;
        if (!_keyboardHook.IsNull)
        {
            if (!PInvoke.UnhookWindowsHookEx(_keyboardHook)) failure = NativeFailure("Windows could not remove the keyboard input observer.");
            else _keyboardHook = default;
        }
        if (!_mouseHook.IsNull)
        {
            if (!PInvoke.UnhookWindowsHookEx(_mouseHook)) failure ??= NativeFailure("Windows could not remove the mouse input observer.");
            else _mouseHook = default;
        }
        if (failure is not null) throw failure;
    }

    private static Win32Exception NativeFailure(string message)
    {
        return new Win32Exception(Marshal.GetLastPInvokeError(), message);
    }

    private static bool IsInputPressed(GlobalHotkeyKey key)
    {
        // The mouse hook reports logical buttons, while GetAsyncKeyState polls physical ones.
        var virtualKey = key == GlobalHotkeyKey.MouseRight &&
                         PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_SWAPBUTTON) != 0
            ? 0x01
            : GetVirtualKey(key);
        return (PInvoke.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    private static bool IsMouseButton(GlobalHotkeyKey key) => key is GlobalHotkeyKey.MouseRight or
        GlobalHotkeyKey.MouseMiddle or GlobalHotkeyKey.MouseX1 or GlobalHotkeyKey.MouseX2;

    private static bool IsMouseMessage(nuint message) => message is PInvoke.WM_RBUTTONDOWN or PInvoke.WM_RBUTTONUP or
        PInvoke.WM_MBUTTONDOWN or PInvoke.WM_MBUTTONUP or PInvoke.WM_XBUTTONDOWN or PInvoke.WM_XBUTTONUP;

    private static int GetVirtualKey(GlobalHotkeyKey key)
    {
        return key switch
        {
            >= GlobalHotkeyKey.F1 and <= GlobalHotkeyKey.F24 => 0x70 + (int)key - (int)GlobalHotkeyKey.F1,
            >= GlobalHotkeyKey.A and <= GlobalHotkeyKey.Z => 0x41 + (int)key - (int)GlobalHotkeyKey.A,
            >= GlobalHotkeyKey.Digit0 and <= GlobalHotkeyKey.Digit9 => 0x30 + (int)key - (int)GlobalHotkeyKey.Digit0,
            GlobalHotkeyKey.Space => 0x20,
            GlobalHotkeyKey.Tab => 0x09,
            GlobalHotkeyKey.CapsLock => 0x14,
            GlobalHotkeyKey.LeftShift => 0xA0,
            GlobalHotkeyKey.RightShift => 0xA1,
            GlobalHotkeyKey.LeftControl => 0xA2,
            GlobalHotkeyKey.RightControl => 0xA3,
            GlobalHotkeyKey.LeftAlt => 0xA4,
            GlobalHotkeyKey.RightAlt => 0xA5,
            GlobalHotkeyKey.Enter => 0x0D,
            GlobalHotkeyKey.Backspace => 0x08,
            GlobalHotkeyKey.Delete => 0x2E,
            GlobalHotkeyKey.Insert => 0x2D,
            GlobalHotkeyKey.Home => 0x24,
            GlobalHotkeyKey.End => 0x23,
            GlobalHotkeyKey.PageUp => 0x21,
            GlobalHotkeyKey.PageDown => 0x22,
            GlobalHotkeyKey.ArrowLeft => 0x25,
            GlobalHotkeyKey.ArrowRight => 0x27,
            GlobalHotkeyKey.ArrowUp => 0x26,
            GlobalHotkeyKey.ArrowDown => 0x28,
            GlobalHotkeyKey.NumLock => 0x90,
            GlobalHotkeyKey.ScrollLock => 0x91,
            GlobalHotkeyKey.PrintScreen => 0x2C,
            GlobalHotkeyKey.Pause => 0x13,
            >= GlobalHotkeyKey.NumPad0 and <= GlobalHotkeyKey.NumPad9 => 0x60 + (int)key - (int)GlobalHotkeyKey.NumPad0,
            GlobalHotkeyKey.NumPadAdd => 0x6B,
            GlobalHotkeyKey.NumPadSubtract => 0x6D,
            GlobalHotkeyKey.NumPadMultiply => 0x6A,
            GlobalHotkeyKey.NumPadDivide => 0x6F,
            GlobalHotkeyKey.NumPadDecimal => 0x6E,
            GlobalHotkeyKey.Backquote => 0xC0,
            GlobalHotkeyKey.Backslash => 0xDC,
            GlobalHotkeyKey.BracketLeft => 0xDB,
            GlobalHotkeyKey.BracketRight => 0xDD,
            GlobalHotkeyKey.Comma => 0xBC,
            GlobalHotkeyKey.Equal => 0xBB,
            GlobalHotkeyKey.Minus => 0xBD,
            GlobalHotkeyKey.Period => 0xBE,
            GlobalHotkeyKey.Quote => 0xDE,
            GlobalHotkeyKey.Semicolon => 0xBA,
            GlobalHotkeyKey.Slash => 0xBF,
            GlobalHotkeyKey.MouseRight => 0x02,
            GlobalHotkeyKey.MouseMiddle => 0x04,
            GlobalHotkeyKey.MouseX1 => 0x05,
            GlobalHotkeyKey.MouseX2 => 0x06,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
    }

    /// <summary>The immutable state published to the latch also carries its event payload.</summary>
    private sealed class State(
        long revision,
        long inputRevision,
        IReadOnlyList<GlobalHotkeyKey> keys,
        bool enabled,
        bool pressed,
        Exception? failure) : GlobalHotkeyStateChangedEventArgs(keys, enabled, pressed, failure)
    {
        public long Revision { get; } = revision;
        public long InputRevision { get; } = inputRevision;
    }

    private sealed record Configuration(
        long Revision,
        IReadOnlyList<GlobalHotkeyKey> Keys,
        bool Enabled,
        TaskCompletionSource Completion,
        CancellationToken Cancellation);
}
