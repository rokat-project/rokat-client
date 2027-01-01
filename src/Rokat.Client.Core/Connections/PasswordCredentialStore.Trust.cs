using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

public sealed partial class PasswordCredentialStore
{
    private long _replacementRevision;

    /// <summary>Signals committed trust replacements to synchronization in this process.</summary>
    public long ReplacementRevision => Interlocked.Read(ref _replacementRevision);

    /// <summary>Reads the public server pins associated with this installation.</summary>
    public Task<IReadOnlyList<ServerTrustPin>> LoadTrustPinsAsync(CancellationToken cancellationToken = default) =>
        _trustStore.LoadTrustPinsAsync(cancellationToken);

    /// <summary>Atomically adds verified pins without replacing existing bindings.</summary>
    public Task SaveTrustPinsAsync(IReadOnlyList<ServerTrustPin> pins,
        CancellationToken cancellationToken = default) => _trustStore.SaveTrustPinsAsync(pins, cancellationToken);

    /// <summary>Serializes the profile and pin writes in vault-then-trust lock order, as for ZIP exports.</summary>
    public async Task SaveVerifiedAsync(IReadOnlyList<StoredServerContext> contexts, IReadOnlyList<ServerTrustPin> pins,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isPortable) throw new InvalidDataException("The portable profile must be prepared before use.");
            await _trustStore.PublishAsync(pins, () => WriteCurrentAsync(contexts, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Retires the old login before publishing the new binding, then discards its credentials.</summary>
    public async Task ReplaceServerTrustAsync(ServerTrustPin expected, ServerTrustPin candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(candidate);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isPortable) throw new InvalidDataException("The portable profile must be prepared before use.");
            StoredServerContext[]? remaining = null;
            await _trustStore.ReplaceAsync(expected, candidate, async pins =>
            {
                var contexts = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
                if (contexts.Any(context => context.InstanceId == candidate.InstanceId ||
                    (context.InstanceId == expected.InstanceId && context.ServerIdentityKey != expected.IdentityKey) ||
                    context.ServerAddress == expected.Address &&
                    (context.InstanceId != expected.InstanceId || context.ServerIdentityKey != expected.IdentityKey) &&
                    !context.IsRetired(pins)))
                    throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch");

                var previous = contexts.SingleOrDefault(context =>
                    context.ServerAddress == expected.Address &&
                    context.InstanceId == expected.InstanceId &&
                    context.ServerIdentityKey == expected.IdentityKey);
                if (previous is null) return;

                // Until the new pin is durable a cancelled or failed replacement must remain recoverable.
                var hidden = previous.AsHidden();
                if (previous != hidden)
                    await WriteCurrentAsync([.. contexts.Select(item => item == previous ? hidden : item)],
                        cancellationToken).ConfigureAwait(false);
                remaining = [.. contexts.Where(item => item != previous)];
            }, cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _replacementRevision);
            if (remaining is null) return;
            try
            {
                await WriteCurrentAsync(remaining, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Trust has committed. Startup retries cleanup of the now retired, disconnected login.
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
