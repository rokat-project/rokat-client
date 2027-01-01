namespace Rokat.Media.Input;

/// <summary>Exposes the latest atomic hotkey binding state to the microphone frame path.</summary>
public interface IPushToTalkLatch
{
    PushToTalkLatchSnapshot Current { get; }
}

/// <summary>Identifies one observed hold binding generation and whether its current key is held.</summary>
public readonly record struct PushToTalkLatchSnapshot(
    long Revision,
    long BindingRevision,
    GlobalHotkeyKey Key,
    bool IsEnabled,
    bool IsPressed,
    Exception? Failure,
    IReadOnlyList<GlobalHotkeyKey>? Keys = null);
