using System.Reflection;
using System.Runtime.InteropServices;
using Rokat.Contracts.Updates;

namespace Rokat.Client.Core.Updates;

/// <summary>Identifies the installed application independently of the server version and API revision.</summary>
public static class ClientBuild
{
    public static string InformationalVersion { get; } =
        typeof(ClientBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ClientBuild).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    public static string Version { get; } = InformationalVersion.Split('+')[0];

    private static readonly string Commit = InformationalVersion.Split('+', 2).ElementAtOrDefault(1) ?? "";
    private static readonly string Origin = Metadata("RokatBuildChannel") ?? "Local";
    private static int _promoted;
    public static event Action? ChannelChanged;

    public static string Revision { get; } = (Commit.Length >= 7 ? Commit[..7] : "—") +
        (Metadata("RokatDirty") == "true" ? "-dirty" : "");
    public static string BuildDate { get; } = Metadata("RokatBuildDate") ?? "—";
    public static string Platform { get; } = (OperatingSystem.IsWindows() ? "Windows" :
        OperatingSystem.IsLinux() ? "Linux" : RuntimeInformation.OSDescription) +
        " " + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    public static string Channel => Volatile.Read(ref _promoted) != 0 ? "Stable" : Origin;
    public static bool SupportsAutomaticUpdates => IsCandidate(Origin);

    private static bool IsCandidate(string channel) => channel.StartsWith("RC.", StringComparison.Ordinal) &&
        channel.Length > 3 && channel[3] != '0' && !channel.AsSpan(3).ContainsAnyExceptInRange('0', '9');

    /// <summary>Matches a verified Stable manifest to the exact candidate installed on this device.</summary>
    internal static bool MatchesPromotion(string origin, string version, string commit, ReleaseManifest release) =>
        IsCandidate(origin) && release is { Product: ReleaseManifestVerifier.Client, Channel: "stable" } &&
        release.Version == version && release.Revision == commit;

    /// <summary>Promotion preserves the RC binaries. Only a verified Stable for this exact commit changes its label.</summary>
    public static bool ObserveVerifiedRelease(ReleaseManifest release)
    {
        if (!MatchesPromotion(Origin, Version, Commit, release)) return false;

        if (Interlocked.Exchange(ref _promoted, 1) == 0) ChannelChanged?.Invoke();
        return true;
    }

    private static string? Metadata(string key) => typeof(ClientBuild).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == key)?.Value;
}
