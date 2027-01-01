using LibVLCSharp.Shared;

namespace Rokat.Media.LibVLC;

/// <summary>Initializes the shared native VLC runtime once before playback or encoding starts.</summary>
internal static class LibVlcRuntime
{
    private static readonly Lazy<bool> Initialized = new(() =>
    {
        var packagedDirectory = Path.Combine(AppContext.BaseDirectory, "libs", "libvlc", "win-x64");
        Core.Initialize(OperatingSystem.IsWindows() && Directory.Exists(packagedDirectory) ? packagedDirectory : null);
        return true;
    });

    public static void Initialize()
    {
        _ = Initialized.Value;
    }
}
