namespace Rokat.Client.Core.Connections;

/// <summary>Persists server identities before any credentials are sent.</summary>
public interface IServerTrustStore
{
    Task<IReadOnlyList<ServerTrustPin>> LoadTrustPinsAsync(CancellationToken cancellationToken = default);
    Task SaveTrustPinsAsync(IReadOnlyList<ServerTrustPin> pins, CancellationToken cancellationToken = default);
}

/// <summary>Publishes verified profile changes with the corresponding new address bindings.</summary>
public interface ITrustedCredentialStore : ICredentialStore, IServerTrustStore
{
    Task SaveVerifiedAsync(IReadOnlyList<StoredServerContext> contexts, IReadOnlyList<ServerTrustPin> pins,
        CancellationToken cancellationToken);

    /// <summary>Replaces the address binding and forgets the old login, retaining the public key history.</summary>
    Task ReplaceServerTrustAsync(ServerTrustPin expected, ServerTrustPin candidate,
        CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("Replacing an address binding is not supported by this store."));
}
