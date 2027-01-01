namespace Rokat.Client.Transport.Http;

/// <summary>Reads both Retry-After header forms using the response clock to avoid client clock skew.</summary>
internal static class HttpRetryAfter
{
    internal static TimeSpan? Read(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter;
        var delay = value?.Delta ?? (value?.Date is { } date
            ? date - (response.Headers.Date ?? DateTimeOffset.UtcNow)
            : null);
        return delay is null
            ? null
            : TimeSpan.FromMilliseconds(Math.Clamp(delay.Value.TotalMilliseconds,
                0, TimeSpan.FromDays(1).TotalMilliseconds));
    }
}
