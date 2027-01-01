using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Tracks bounded, origin-isolated server clock samples for token scheduling without trusting the client wall clock.</summary>
public sealed partial class HttpAppApi : IServerClock
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _clockSync = new();
    private readonly Dictionary<Uri, (DateTimeOffset Utc, long Timestamp)> _serverClocks = [];

    public DateTimeOffset? GetServerUtcNow(Uri serverAddress)
    {
        lock (_clockSync)
        {
            return _serverClocks.TryGetValue(serverAddress, out var sample)
                ? sample.Utc + _clock.GetElapsedTime(sample.Timestamp)
                : null;
        }
    }

    private void ObserveServerClock(Uri address, DateTimeOffset? serverDate, long requestStarted)
    {
        if (serverDate is null || serverDate <= DateTimeOffset.UnixEpoch) return;
        lock (_clockSync)
        {
            // Date is rounded to seconds. Include that uncertainty and the full request duration
            // so scheduling errs towards early renewal rather than extending token validity.
            var timestamp = _clock.GetTimestamp();
            var estimate = serverDate.Value.AddSeconds(1) + _clock.GetElapsedTime(requestStarted, timestamp);
            if (_serverClocks.TryGetValue(address, out var previous))
            {
                var advanced = previous.Utc + _clock.GetElapsedTime(previous.Timestamp, timestamp);
                if (advanced > estimate) estimate = advanced;
            }
            else if (_serverClocks.Count >= 128)
            {
                _serverClocks.Remove(_serverClocks.Keys.First());
            }

            _serverClocks[address] = (estimate, timestamp);
        }
    }
}
