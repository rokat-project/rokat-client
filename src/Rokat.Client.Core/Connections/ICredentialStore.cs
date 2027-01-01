namespace Rokat.Client.Core.Connections;

/// <summary>Stores local server profiles and opaque session credentials.</summary>
public interface ICredentialStore
{
    Task<IReadOnlyList<StoredServerContext>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(IReadOnlyList<StoredServerContext> contexts, CancellationToken cancellationToken = default);
}
