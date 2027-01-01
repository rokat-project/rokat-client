using Rokat.Client.Core.Files;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Retains scoped link metadata and image bytes under the shared memory, request and reset budgets.</summary>
public sealed partial class ClientCache
{
    internal async Task<T> ReadLinkPreviewAsync<T>(string scope, Func<CancellationToken, Task<T>> read,
        Func<T, long> size, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = lifetime.Token;
        var id = "link:" + ImageFileCache.Hash(scope);

        var cached = FindCurrent(token, out var found);
        if (found) return cached!;
        return await LoadSharedAsync(id, async readToken =>
        {
            var resident = FindCurrent(readToken, out var retained);
            if (retained) return resident!;
            var value = await read(readToken).ConfigureAwait(false);
            var budget = await ReserveAsync(checked(size(value) + 512), readToken).ConfigureAwait(false);
            try
            {
                Publish(id, new LinkValue<T>(value, DateTimeOffset.UtcNow.AddMinutes(5)), () => true, () =>
                {
                    budget.Dispose();
                    return Task.CompletedTask;
                }, readToken);
            }
            catch
            {
                budget.Dispose();
                throw;
            }

            return value;
        }, token).ConfigureAwait(false);

        T? FindCurrent(CancellationToken currentToken, out bool isFound)
        {
            lock (_gate)
            {
                currentToken.ThrowIfCancellationRequested();
                if (Find<LinkValue<T>>(id) is { } entry)
                {
                    if (entry.Expires > DateTimeOffset.UtcNow)
                    {
                        isFound = true;
                        return entry.Value;
                    }

                    Remove(id);
                }

                isFound = false;
                return default;
            }
        }
    }

    private sealed record LinkValue<T>(T Value, DateTimeOffset Expires);
}
