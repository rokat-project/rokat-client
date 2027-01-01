namespace Rokat.Client.Core.News;

/// <summary>Reads public Rokat news without a server profile or an external account.</summary>
public interface IOfficialNewsSource
{
    Task<IReadOnlyList<NewsItem>> ReadAsync(string language, CancellationToken cancellationToken);

    async Task<OfficialNewsReadResult> ReadResultAsync(string language, CancellationToken cancellationToken) =>
        new(await ReadAsync(language, cancellationToken).ConfigureAwait(false), IsCurrent: true);
}

/// <summary>Distinguishes a completed read from a verified cached feed served during an outage.</summary>
public sealed record OfficialNewsReadResult(IReadOnlyList<NewsItem> Items, bool IsCurrent);
