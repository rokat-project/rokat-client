using Rokat.Contracts.Updates;

namespace Rokat.Client.Core.Updates;

public enum ReleaseProduct
{
    WindowsClient,
    LinuxServer
}

/// <summary>Describes a verified stable release, retaining the original signed bytes for the independent updater.</summary>
public sealed record StableRelease(ReleaseManifest Manifest, SignedRelease Envelope,
    DateTimeOffset CheckedAt, DateTimeOffset ExpiresAt)
{
    public ReleaseProduct Product => Manifest.Product == ReleaseManifestVerifier.Client
        ? ReleaseProduct.WindowsClient : ReleaseProduct.LinuxServer;
    public Uri Page => new(Manifest.Page);
    public string Notes => Manifest.Notes;

    public bool IsNewerThan(string? installedVersion) =>
        SemanticVersion.IsBelow(installedVersion?.StartsWith('v') == true ? installedVersion[1..] : installedVersion,
            Manifest.Version);
}

public sealed record DownloadedRelease(string PackagePath, string ManifestPath);
