namespace Rokat.Client.Core.Transport;

/// <summary>Estimates a server's UTC time from its responses and monotonic elapsed time, never from the client wall clock.</summary>
public interface IServerClock
{
    DateTimeOffset? GetServerUtcNow(Uri serverAddress);
}
