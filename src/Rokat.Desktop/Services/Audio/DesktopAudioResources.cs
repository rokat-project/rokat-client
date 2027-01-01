using System.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Services.Audio;

/// <summary>Owns one lazily created mixer shared by voice playback, notification sound and the AEC render reference.</summary>
public sealed class DesktopAudioResources : IEventSoundPlayer, IAsyncDisposable
{
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, SoundLane> _lanes = new(StringComparer.Ordinal);
    private CancellationTokenSource _notificationLifetime = new();
    private bool _doNotDisturb;
    private bool _disposed;
    private long _lastMessage;
    private long _lastMention;
    private readonly Lazy<Task<MiniAudioPlaybackMixer>> _mixer;
    private MiniAudioPlaybackMixer? _createdMixer;
    private float _eventSoundGain;

    public DesktopAudioResources()
    {
        _eventSoundGain = (float)(DesktopAudioPreferences.Load().EventSoundGainPercent / 100);
        _mixer = new Lazy<Task<MiniAudioPlaybackMixer>>(() => Task.Run(() =>
        {
            var mixer = new MiniAudioPlaybackMixer(new AudioPlaybackMixerOptions(
                MaxQueueMilliseconds: 100, AdaptiveRebuffer: true));
            mixer.SetOutputGain((float)(DesktopAudioPreferences.Load().OutputGainPercent / 100));
            lock (_sync)
            {
                mixer.SetSoundGain(_eventSoundGain);
                _createdMixer = mixer;
            }

            return mixer;
        }));
        DesktopAudioPreferences.EventSoundVolumeChanged += OnEventSoundVolumeChanged;
    }

    private void OnEventSoundVolumeChanged(double percent)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _eventSoundGain = (float)(percent / 100);
            _createdMixer?.SetSoundGain(_eventSoundGain);
        }
    }

    private MixerEventSoundPlayer? _events;

    public Task<MiniAudioPlaybackMixer> GetMixerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _mixer.Value.WaitAsync(cancellationToken);
        }
    }

    public Task PlayAsync(AppSound sound, CancellationToken cancellationToken = default)
    {
        return PlayTrackedAsync(sound, false, cancellationToken);
    }

    public Task PlayNotificationAsync(AppSound sound, CancellationToken cancellationToken = default)
    {
        return PlayTrackedAsync(sound, true, cancellationToken);
    }

    public void SetDoNotDisturb(bool enabled)
    {
        CancellationTokenSource? previous = null;
        lock (_sync)
        {
            if (_disposed || _doNotDisturb == enabled) return;
            _doNotDisturb = enabled;
            if (enabled)
            {
                previous = _notificationLifetime;
                _notificationLifetime = new CancellationTokenSource();
            }
        }

        previous?.Cancel();
        previous?.Dispose();
    }

    private Task PlayTrackedAsync(AppSound sound, bool notification, CancellationToken cancellationToken)
    {
        SoundRequest? superseded;
        SoundRequest? playing;
        SoundRequest request;
        lock (_sync)
        {
            if (_disposed || (notification && _doNotDisturb)) return Task.CompletedTask;
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (sound is AppSound.Message or AppSound.Mention)
            {
                var now = Stopwatch.GetTimestamp();
                ref var previousMessage = ref sound == AppSound.Mention ? ref _lastMention : ref _lastMessage;
                if ((previousMessage != 0 &&
                     Stopwatch.GetElapsedTime(previousMessage, now) < TimeSpan.FromSeconds(1)) ||
                    (sound == AppSound.Message && _lastMention != 0 &&
                     Stopwatch.GetElapsedTime(_lastMention, now) < TimeSpan.FromSeconds(1)))
                    return Task.CompletedTask;
                previousMessage = now;
            }

            var linked = notification
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token,
                    _notificationLifetime.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            request = new SoundRequest(sound, notification, linked, cancellationToken);
            var name = MixerEventSoundPlayer.Lane(sound);
            if (!_lanes.TryGetValue(name, out var lane)) _lanes.Add(name, lane = new SoundLane());
            superseded = lane.Pending;
            playing = lane.Current;
            lane.Pending = request;
            // A lane has one worker and one replaceable pending request. Bursts cannot
            // consume task slots and reject the final microphone or connection state.
            lane.Worker ??= Task.Run(() => PlayLaneAsync(lane), CancellationToken.None);
        }

        playing?.Cancel();
        superseded?.Complete();
        superseded?.Dispose();

        return request.Completion.Task;
    }

    private async Task PlayLaneAsync(SoundLane lane)
    {
        while (true)
        {
            SoundRequest request;
            lock (_sync)
            {
                if (lane.Pending is null)
                {
                    lane.Worker = null;
                    return;
                }

                request = lane.Pending;
                lane.Pending = null;
                lane.Current = request;
            }

            try
            {
                await PlayCoreAsync(request.Sound, request.Notification, request.Token).ConfigureAwait(false);
                request.Complete();
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
            {
                request.Complete();
            }
            catch (Exception error)
            {
                request.Completion.TrySetException(error);
            }
            finally
            {
                lock (_sync)
                {
                    lane.Current = null;
                }

                request.Dispose();
            }
        }
    }

    private async Task PlayCoreAsync(AppSound sound, bool notification, CancellationToken cancellationToken)
    {
        var mixer = await GetMixerAsync(cancellationToken).ConfigureAwait(false);
        await mixer.EnsureStartedAsync(DesktopAudioPreferences.Load().OutputId, cancellationToken)
            .ConfigureAwait(false);
        var player = _events;
        if (player is null)
        {
            var created = new MixerEventSoundPlayer(mixer);
            player = Interlocked.CompareExchange(ref _events, created, null) ?? created;
        }

        if (notification) await player.PlayNotificationAsync(sound, cancellationToken).ConfigureAwait(false);
        else await player.PlayAsync(sound, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] playing;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            DesktopAudioPreferences.EventSoundVolumeChanged -= OnEventSoundVolumeChanged;
            playing = [.. _lanes.Values.Select(lane => lane.Worker).OfType<Task>()];
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(playing).ConfigureAwait(false);
        }
        catch (Exception)
        {
            /* Playback callers observe errors; cleanup must still release the device. */
        }

        if (_events is { } events)
            try
            {
                await events.FinishDecodingAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                /* Retire the decoder tasks before releasing their native engine. */
            }

        _notificationLifetime.Dispose();
        _lifetime.Dispose();
        if (!_mixer.IsValueCreated) return;
        var mixer = await _mixer.Value.ConfigureAwait(false);
        await mixer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Keeps one active operation and only the newest pending sound for a fixed event group.</summary>
    private sealed class SoundLane
    {
        public SoundRequest? Current { get; set; }
        public SoundRequest? Pending { get; set; }
        public Task? Worker { get; set; }
    }

    /// <summary>Owns cancellation and completion of one sound request, including internal supersession.</summary>
    private sealed class SoundRequest(
        AppSound sound,
        bool notification,
        CancellationTokenSource cancellation,
        CancellationToken callerToken) : IDisposable
    {
        public AppSound Sound { get; } = sound;
        public bool Notification { get; } = notification;
        public CancellationToken Token { get; } = cancellation.Token;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Cancel()
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                /* The worker already completed this request. */
            }
        }

        public void Complete()
        {
            if (callerToken.IsCancellationRequested) Completion.TrySetCanceled(callerToken);
            else Completion.TrySetResult();
        }

        public void Dispose()
        {
            cancellation.Dispose();
        }
    }
}
