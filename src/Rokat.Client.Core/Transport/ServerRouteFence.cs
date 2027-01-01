namespace Rokat.Client.Core.Transport;

/// <summary>Captures route authority before a connection action may wait behind another operation.</summary>
public sealed class ServerRouteFence
{
    internal ServerRouteFence(Uri origin, Guid? generation, bool changed)
    {
        Origin = origin;
        Generation = generation;
        Changed = changed;
    }

    public Uri Origin { get; }
    internal Guid? Generation { get; }
    public bool Changed { get; }
}
