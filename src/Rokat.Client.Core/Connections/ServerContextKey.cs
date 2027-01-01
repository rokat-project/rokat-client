namespace Rokat.Client.Core.Connections;

/// <summary>Stable identity for one server instance and normalized API address.</summary>
public sealed record ServerContextKey
{
    public ServerContextKey(Guid instanceId, Uri serverAddress)
    {
        if (instanceId == Guid.Empty)
            throw new ArgumentException("The server instance is required.", nameof(instanceId));
        InstanceId = instanceId;
        ServerAddress = ServerContext.NormalizeAddress(serverAddress);
    }

    public Guid InstanceId { get; }
    public Uri ServerAddress { get; }
}
