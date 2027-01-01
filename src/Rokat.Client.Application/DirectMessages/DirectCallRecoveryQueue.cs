using System.Threading.Channels;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Retains a local route loss independently of the bounded queue of retried ICE descriptions.</summary>
internal sealed class DirectCallRecoveryQueue
{
    private readonly Channel<DirectCallSignal?> _events =
        Channel.CreateBounded<DirectCallSignal?>(DirectCallSignal.MaximumFragments + 2);
    private int _routeLost;

    internal bool TryWrite(DirectCallSignal signal) => _events.Writer.TryWrite(signal);

    internal void ReportRouteLoss()
    {
        // A null marker only wakes an idle reader. A full queue already guarantees a wake-up.
        if (Interlocked.Exchange(ref _routeLost, 1) == 0) _events.Writer.TryWrite(null);
    }

    internal async ValueTask<DirectCallSignal?> ReadTriggerAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _routeLost, 0) != 0) return null;
            if (await _events.Reader.ReadAsync(token).ConfigureAwait(false) is { } signal) return signal;
        }
    }

    internal async ValueTask<DirectCallSignal> ReadSignalAsync(CancellationToken token)
    {
        // Receiving an SDP fragment in the active round cannot acknowledge a new route loss.
        while (true)
        {
            if (await _events.Reader.ReadAsync(token).ConfigureAwait(false) is { } signal) return signal;
        }
    }
}
