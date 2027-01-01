namespace Rokat.Client.Core.Transport;

/// <summary>Calculates retry delays that respect the server's minimum delay.</summary>
public static class ApiRetryDelay
{
    public static TimeSpan GetMinimumDelay(TimeSpan backoff, TimeSpan? retryAfter = null)
    {
        var serverDelay = retryAfter.GetValueOrDefault();
        return serverDelay > backoff ? serverDelay : backoff;
    }

    public static TimeSpan WithJitter(TimeSpan backoff, TimeSpan? retryAfter = null)
    {
        var minimum = GetMinimumDelay(backoff, retryAfter).TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Clamp(minimum * (1 + Random.Shared.NextDouble() * 0.5),
            1, TimeSpan.FromDays(1).TotalMilliseconds));
    }
}
