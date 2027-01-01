using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Transport.Network;

namespace Rokat.Client.Application.Network.Discovery;

/// <summary>Fetches recommendations and verified public cards for the user's explicit search.</summary>
public sealed class NetworkDiscoveryService(IPublicNetworkCardClient cardClient, int maximumConcurrency = 4)
{
    private readonly IPublicNetworkCardClient _cardClient = cardClient ?? throw new ArgumentNullException(nameof(cardClient));

    /// <summary>Optional per-search budget for inline icon bytes. Every verified server still participates in ranking.</summary>
    public long MaximumRetainedIconBytes { get; init; } = long.MaxValue;

    /// <summary>Reads all pages, keeps partial source results, verifies candidate cards and ranks unique votes.</summary>
    public Task<NetworkDiscoveryResult> SearchAsync(IEnumerable<NetworkDiscoverySource> sources,
        ReadOnlyMemory<byte> ownSeed, CancellationToken ct = default) =>
        SearchAsync(sources, ownSeed, null, ct);

    /// <summary>Reports verified cards and later changes in vote totals while other pages are still loading.</summary>
    public async Task<NetworkDiscoveryResult> SearchAsync(IEnumerable<NetworkDiscoverySource> sources,
        ReadOnlyMemory<byte> ownSeed, Func<NetworkCandidate, Task>? onVerified, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (maximumConcurrency is < 1 or > 32) throw new InvalidOperationException("Invalid network discovery concurrency limit.");
        if (ownSeed.Length != 32) throw new ArgumentException("The recommendation seed must contain 32 bytes.", nameof(ownSeed));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = new Queue<SourceCursor>(sources.Select(source => new SourceCursor(source)));
        var candidates = new Dictionary<Guid, CandidateVotes>();
        var pending = new Queue<CandidateVotes>();
        var failures = new List<NetworkDiscoverySourceFailure>();
        var inactive = 0;
        var jobs = new List<Task<DiscoveryRead>>();
        var pages = 0;
        var cards = 0;
        var remainingIconBytes = MaximumRetainedIconBytes;
        // A single consumer owns all votes. Only network reads run concurrently, with independent
        // limits so even a full set of slow sources leaves capacity for card verification.
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                while (cards < maximumConcurrency && pending.TryDequeue(out var candidate))
                {
                    jobs.Add(VerifyAsync(candidate, candidate.Unchecked.Dequeue(), lifetime.Token));
                    cards++;
                }
                while (pages < maximumConcurrency && remaining.TryDequeue(out var source))
                {
                    jobs.Add(ReadPageAsync(source, lifetime.Token));
                    pages++;
                }
                if (jobs.Count == 0) break;
                var completed = await Task.WhenAny(jobs).ConfigureAwait(false);
                jobs.Remove(completed);
                ct.ThrowIfCancellationRequested();
                var result = await completed.ConfigureAwait(false);
                switch (result)
                {
                    case PageRead pageRead:
                        {
                            pages--;
                            var (cursor, page, disabled) = pageRead;
                            if (disabled)
                            {
                                inactive++;
                                continue;
                            }
                            if (page?.Entries is null)
                            {
                                failures.Add(new NetworkDiscoverySourceFailure(cursor.Source.Name, "Unable to load recommendations from this source."));
                                continue;
                            }
                            var changed = MergePage(page, candidates, ownSeed.Span);
                            foreach (var item in changed.OrderByDescending(x => x.Tags.Count).ThenBy(x => x.Id))
                            {
                                ct.ThrowIfCancellationRequested();
                                if (item.Card is not null)
                                {
                                    if (onVerified is not null) await onVerified(item.Result()).ConfigureAwait(false);
                                    continue;
                                }

                                if (item is not { Scheduled: false, Unchecked.Count: > 0 }) continue;
                                item.Scheduled = true;
                                pending.Enqueue(item);
                            }
                            if (string.IsNullOrEmpty(page.NextCursor)) continue;
                            if (!cursor.Seen.Add(page.NextCursor))
                                failures.Add(new NetworkDiscoverySourceFailure(cursor.Source.Name, "The recommendation cursor repeated."));
                            else
                            {
                                cursor.Next = page.NextCursor;
                                remaining.Enqueue(cursor);
                            }
                            break;
                        }
                    case CardRead read:
                        {
                            cards--;
                            var (item, address, card, unavailable) = read;
                            item.Unavailable |= unavailable;
                            if (card is not null)
                            {
                                // The public card already contains its image. Never refetch a card just for the icon.
                                if (card.Icon is { } icon)
                                {
                                    if (icon.Length <= remainingIconBytes) remainingIconBytes -= icon.Length;
                                    else card = card with { Icon = null, IconContentType = null };
                                }
                                item.Card = card;
                                item.VerifiedAddress = address;
                                if (onVerified is not null) await onVerified(item.Result()).ConfigureAwait(false);
                            }
                            else if (item.Unchecked.Count > 0) pending.Enqueue(item);
                            else item.Scheduled = false;
                            break;
                        }
                }
            }
        }
        finally
        {
            if (jobs.Count != 0)
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                Task drain = Task.WhenAll(jobs);
                await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        ct.ThrowIfCancellationRequested();
        return new NetworkDiscoveryResult((NetworkCandidate[])[.. candidates.Values.Where(item => item.Card is not null || item.Unavailable)
            .Select(item => item.Result()).Order(NetworkCandidateComparer.Instance)], failures, inactive);
    }

    private static HashSet<CandidateVotes> MergePage(NetworkPageDto page, Dictionary<Guid, CandidateVotes> candidates,
        ReadOnlySpan<byte> ownSeed)
    {
        var changed = new HashSet<CandidateVotes>();
        foreach (var record in page.Entries)
        {
            if (record is not { Length: > 0 and <= 2048 } || !NetworkRecommendationCodec.TryDecode(record, out var item))
                continue;
            if (CryptographicOperations.FixedTimeEquals(
                    NetworkRecommendationCodec.ComputeVoteTag(item.InstanceId, ownSeed), item.VoteTag)) continue;
            if (!candidates.TryGetValue(item.InstanceId, out var candidate))
                candidates.Add(item.InstanceId, candidate = new CandidateVotes(item.InstanceId));
            if (candidate.Tags.Add(Convert.ToHexString(item.VoteTag))) changed.Add(candidate);
            if (candidate.Card is not null || !candidate.Addresses.Add(item.Address)) continue;

            candidate.Unchecked.Enqueue(item.Address);
            changed.Add(candidate);
        }
        return changed;
    }

    private static async Task<DiscoveryRead> ReadPageAsync(SourceCursor cursor, CancellationToken token)
    {
        try
        {
            if (!await cursor.ResolveAsync(token).ConfigureAwait(false))
                return new PageRead(cursor, null, Disabled: true);
            return cursor.Source.ReadPage is { } read
                ? new PageRead(cursor, await read(cursor.Next, token).ConfigureAwait(false))
                : new PageRead(cursor, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new PageRead(cursor, null); }
    }

    private async Task<DiscoveryRead> VerifyAsync(CandidateVotes candidate, string address, CancellationToken token)
    {
        try
        {
            var card = await _cardClient.ReadAsync(address, candidate.Id, token).ConfigureAwait(false);
            return new CardRead(candidate, address, card, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (NetworkCardIneligibleException) { return new CardRead(candidate, address, null, false); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                                      OperationCanceledException or TimeoutException or JsonException or ArgumentException)
        { return new CardRead(candidate, address, null, true); }
    }

    private sealed class SourceCursor(NetworkDiscoverySource source)
    {
        public NetworkDiscoverySource Source { get; private set; } = source;
        public string? Next { get; set; }
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public async ValueTask<bool> ResolveAsync(CancellationToken token)
        {
            if (Next is not null || Source.Resolve is not { } resolve) return true;
            var verified = await resolve(token).ConfigureAwait(false);
            if (verified is null) return false;
            Source = verified;
            return true;
        }
    }

    private abstract record DiscoveryRead;
    private sealed record PageRead(SourceCursor Cursor, NetworkPageDto? Page, bool Disabled = false) : DiscoveryRead;
    private sealed record CardRead(CandidateVotes Candidate, string Address, NetworkCardDto? Card, bool Unavailable) : DiscoveryRead;

    /// <summary>Tracks a server once across sources, including fallback origins received on later pages.</summary>
    private sealed class CandidateVotes(Guid id)
    {
        public Guid Id { get; } = id;
        public HashSet<string> Addresses { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);
        public Queue<string> Unchecked { get; } = new();
        public bool Scheduled { get; set; }
        public bool Unavailable { get; set; }
        public NetworkCardDto? Card { get; set; }
        public string? VerifiedAddress { get; set; }

        public NetworkCandidate Result() => new(Id, Card?.Name ?? Id.ToString("N"), Tags.Count,
            VerifiedAddress ?? Addresses.First(), Card, Card is null ? "No verified public card is available." : null);
    }
}

/// <summary>Resolves capabilities once before reading pages. A null resolution means the server does not participate.</summary>
public sealed record NetworkDiscoverySource(string Name,
    Func<string?, CancellationToken, Task<NetworkPageDto>>? ReadPage,
    Func<CancellationToken, Task<NetworkDiscoverySource?>>? Resolve = null);

/// <summary>A verified candidate ranked by distinct profile votes.</summary>
public sealed record NetworkCandidate(Guid InstanceId, string Name, int RecommenderCount, string Address,
    NetworkCardDto? Card, string? Error);

/// <summary>Orders candidates consistently as verified cards arrive and in the final result.</summary>
public sealed class NetworkCandidateComparer : IComparer<NetworkCandidate>
{
    public static NetworkCandidateComparer Instance { get; } = new();
    public int Compare(NetworkCandidate? left, NetworkCandidate? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return 1;
        if (right is null) return -1;
        var comparison = right.RecommenderCount.CompareTo(left.RecommenderCount);
        if (comparison != 0) return comparison;
        comparison = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        return comparison != 0 ? comparison : left.InstanceId.CompareTo(right.InstanceId);
    }
}

/// <summary>A connected source whose recommendation pages could not all be read.</summary>
public sealed record NetworkDiscoverySourceFailure(string SourceName, string Message);

/// <summary>Sorted server cards and non-fatal source failures.</summary>
public sealed record NetworkDiscoveryResult(IReadOnlyList<NetworkCandidate> Candidates,
    IReadOnlyList<NetworkDiscoverySourceFailure> Failures, int InactiveSourceCount = 0);
