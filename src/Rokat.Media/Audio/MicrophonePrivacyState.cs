namespace Rokat.Media.Audio;

[Flags]
internal enum MicrophonePrivacyReason
{
    Muted = 1,
    Deafened = 2,
    MicrophoneTest = 4,
    VoiceMessage = 8,
    RoomTransition = 16,
    PushToTalkEnabled = 32,
    PushToTalkPressed = 64
}

/// <summary>Owns microphone privacy decisions and atomically versions changes observed by capture workers.</summary>
internal sealed class MicrophonePrivacyState
{
    private Snapshot _snapshot = new(0, 0, 0);

    public long Version => Volatile.Read(ref _snapshot).Version;
    public bool PushToTalkEnabled => HasReason(MicrophonePrivacyReason.PushToTalkEnabled);

    public long? GetPushToTalkPressVersion(long captureEpoch)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        const MicrophonePrivacyReason pressed =
            MicrophonePrivacyReason.PushToTalkEnabled | MicrophonePrivacyReason.PushToTalkPressed;
        return snapshot.Version == captureEpoch && (snapshot.Reasons & pressed) == pressed
            ? snapshot.PushToTalkPressVersion
            : null;
    }

    public bool IsClosed
    {
        get
        {
            var reasons = Volatile.Read(ref _snapshot).Reasons;
            const MicrophonePrivacyReason suppressors =
                MicrophonePrivacyReason.Muted | MicrophonePrivacyReason.Deafened |
                MicrophonePrivacyReason.MicrophoneTest | MicrophonePrivacyReason.VoiceMessage |
                MicrophonePrivacyReason.RoomTransition;
            return (reasons & suppressors) != 0 ||
                   ((reasons & MicrophonePrivacyReason.PushToTalkEnabled) != 0 &&
                    (reasons & MicrophonePrivacyReason.PushToTalkPressed) == 0);
        }
    }

    public bool IsClosedExceptPushToTalk
    {
        get
        {
            const MicrophonePrivacyReason suppressors =
                MicrophonePrivacyReason.Muted | MicrophonePrivacyReason.Deafened |
                MicrophonePrivacyReason.MicrophoneTest | MicrophonePrivacyReason.VoiceMessage |
                MicrophonePrivacyReason.RoomTransition;
            return (Volatile.Read(ref _snapshot).Reasons & suppressors) != 0;
        }
    }

    public bool HasReason(MicrophonePrivacyReason reason)
    {
        return (Volatile.Read(ref _snapshot).Reasons & reason) != 0;
    }

    public void Change(MicrophonePrivacyReason reason, bool enabled)
    {
        Update(current =>
            enabled ? current | reason : current & ~reason);
    }

    public void ConfigurePushToTalk(bool enabled)
    {
        Update(current =>
            (enabled
                ? current | MicrophonePrivacyReason.PushToTalkEnabled
                : current & ~MicrophonePrivacyReason.PushToTalkEnabled) &
            ~MicrophonePrivacyReason.PushToTalkPressed);
    }

    private void Update(Func<MicrophonePrivacyReason, MicrophonePrivacyReason> change)
    {
        while (true)
        {
            var current = Volatile.Read(ref _snapshot);
            var reasons = change(current.Reasons);
            if (reasons == current.Reasons) return;
            // Without a platform latch, identify each hold independently of mute and other privacy changes.
            var pressed = (reasons & ~current.Reasons & MicrophonePrivacyReason.PushToTalkPressed) != 0;
            var updated = new Snapshot(reasons, current.Version + 1,
                pressed ? current.Version + 1 : current.PushToTalkPressVersion);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updated, current), current)) return;
        }
    }

    private sealed record Snapshot(MicrophonePrivacyReason Reasons, long Version, long PushToTalkPressVersion);
}
