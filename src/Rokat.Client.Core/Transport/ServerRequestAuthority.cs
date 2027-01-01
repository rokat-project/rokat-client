namespace Rokat.Client.Core.Transport;

/// <summary>An opaque local authorization for a specific verified peer and transport generation.</summary>
public sealed class ServerRequestAuthority
{
    internal ServerRequestAuthority(Uri origin, Guid instanceId, string identityKey, Guid generation)
    {
        Origin = origin;
        InstanceId = instanceId;
        IdentityKey = identityKey;
        Generation = generation;
    }

    public Uri Origin { get; }
    public Guid InstanceId { get; }
    public string IdentityKey { get; }
    internal Guid Generation { get; }
}
