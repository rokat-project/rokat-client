using Rokat.Contracts.Updates;

namespace Rokat.Client.Core.Updates;

public enum UpdateMode
{
    Automatic,
    Notify,
    Manual
}

/// <summary>Describes installation state; a successful update identifies a committed, running version.</summary>
public sealed record InstalledUpdateState(string? StagedVersion, string? FailedVersion,
    string? SuccessfulVersion = null, string? SuccessfulUpdateId = null, bool IsTrialPending = false,
    string? PreviousVersion = null, bool? WasManualRestore = null)
{
    public bool IsReady => StagedVersion != FailedVersion && SemanticVersion.IsBelow(ClientBuild.Version, StagedVersion);
}

/// <summary>Separates the user's update policy from the support floor of a particular connection.</summary>
public static class UpdatePolicy
{
    public static bool CheckAutomatically(UpdateMode mode) => mode is UpdateMode.Automatic or UpdateMode.Notify;

    public static bool ShouldStage(UpdateMode mode, StableRelease? client, InstalledUpdateState state) =>
        mode == UpdateMode.Automatic && client is { Product: ReleaseProduct.WindowsClient } &&
        client.IsNewerThan(ClientBuild.Version) && client.Manifest.Version != state.FailedVersion &&
        (!state.IsReady || client.IsNewerThan(state.StagedVersion));

    public static bool ShouldApplyAtStartup(UpdateMode mode, InstalledUpdateState state) =>
        mode == UpdateMode.Automatic && state.IsReady;

}
