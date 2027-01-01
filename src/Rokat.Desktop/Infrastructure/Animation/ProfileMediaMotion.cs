namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Shares the profile media animation preference with attached playback controls.</summary>
internal static class ProfileMediaMotion
{
    internal static bool IsAllowed { get; private set; } = true;
    internal static event Action? PreferenceChanged;

    internal static void SetAllowed(bool value)
    {
        IsAllowed = value;
        PreferenceChanged?.Invoke();
    }
}
