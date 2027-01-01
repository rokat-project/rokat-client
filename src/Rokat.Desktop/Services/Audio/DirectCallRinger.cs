using System.Diagnostics;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Audio;
using Serilog;

namespace Rokat.Desktop.Services.Audio;

/// <summary>Repeats the incoming or outgoing call tone while a call is waiting for its next state.</summary>
internal sealed class DirectCallRinger(IEventSoundPlayer player, ILogger logger) : IDisposable
{
    private CancellationTokenSource? _ringLifetime;
    private Guid? _callId;
    private DirectCallState? _state;
    private bool _disposed;

    public void Update(DirectCallOverview? call, bool suppressIncoming)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var shouldRing = call is not null &&
                         (call.State == DirectCallState.Calling ||
                          call.State == DirectCallState.Incoming && !suppressIncoming);
        var nextState = shouldRing ? call!.State : (DirectCallState?)null;
        var nextId = shouldRing ? call!.Id : (Guid?)null;
        if (_callId == nextId && _state == nextState) return;

        StopRinging();
        _callId = nextId;
        _state = nextState;
        if (!shouldRing) return;

        var lifetime = new CancellationTokenSource();
        _ringLifetime = lifetime;
        _ = RingAsync(call!.State, lifetime.Token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopRinging();
    }

    private void StopRinging()
    {
        var lifetime = _ringLifetime;
        _ringLifetime = null;
        if (lifetime is null) return;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async Task RingAsync(DirectCallState state, CancellationToken token)
    {
        var sound = state == DirectCallState.Incoming ? AppSound.IncomingRing : AppSound.OutgoingRing;
        // Each embedded ringtone includes the pause at the end of its cycle.
        var interval = state == DirectCallState.Incoming ? TimeSpan.FromSeconds(2.4) : TimeSpan.FromSeconds(2.2);

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var startedAt = Stopwatch.GetTimestamp();
                if (state == DirectCallState.Incoming)
                    await player.PlayNotificationAsync(sound, token).ConfigureAwait(false);
                else
                    await player.PlayAsync(sound, token).ConfigureAwait(false);

                var remaining = interval - Stopwatch.GetElapsedTime(startedAt);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "DirectCall.Ringtone");
        }
    }
}
