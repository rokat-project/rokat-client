using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Remembers the server identity independently of a visible profile or session.</summary>
public sealed record ServerTrustPin(Uri Address, Guid InstanceId, string IdentityKey)
{
    /// <summary>Retains a previous identity without authorizing that address.</summary>
    public bool Retired { get; init; }

    /// <summary>Checks the address and the canonical P-256 public key representation.</summary>
    public static ServerTrustPin Create(Uri address, Guid instanceId, string? identityKey)
    {
        if (instanceId == Guid.Empty || !ServerIdentity.IsValidPublicKey(identityKey) ||
            !ClientApplicationAddressPolicy.IsValidHttpOrigin(address))
            throw new InvalidDataException("The server identity is incomplete.");
        return new ServerTrustPin(ServerContext.NormalizeAddress(address), instanceId, identityKey!);
    }

    /// <summary>All historical keys remain pinned to their instance. Only active pins authorize addresses.</summary>
    public static void RequireCompatible(IEnumerable<ServerTrustPin> pins, ServerTrustPin candidate)
    {
        if (pins.Any(pin =>
                pin.InstanceId == candidate.InstanceId && pin.IdentityKey != candidate.IdentityKey ||
                !pin.Retired && !candidate.Retired && pin.Address == candidate.Address &&
                pin.InstanceId != candidate.InstanceId))
            throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");
    }
}
