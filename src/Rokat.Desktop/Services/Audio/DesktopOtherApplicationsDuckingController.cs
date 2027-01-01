using System.Diagnostics;
using Rokat.Client.Core.Media;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Services.Audio;

/// <summary>Applies client-wide ducking preferences during remote microphone speech in a connected room.</summary>
internal sealed class DesktopOtherApplicationsDuckingController : IDisposable
{
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(500);
    private readonly Lock _sync = new();
    private readonly IOtherApplicationsAudioDucking _audio;
    private readonly Timer _releaseTimer;
    private GlobalMediaCoordinator? _media;
    private bool _enabled;
    private float _volume;
    private bool _active;
    private bool _releasePending;
    private long _releaseStarted;
    private bool _disposed;

    public DesktopOtherApplicationsDuckingController(IOtherApplicationsAudioDucking audio)
    {
        _audio = audio;
        _releaseTimer = new Timer(OnReleaseTimer);
        var preferences = DesktopAudioPreferences.Load();
        _enabled = preferences.IsOtherApplicationsDuckingEnabled;
        _volume = (float)(preferences.OtherApplicationsVolumePercent / 100);
        DesktopAudioPreferences.OtherApplicationsDuckingChanged += OnPreferencesChanged;
    }

    public void Attach(GlobalMediaCoordinator media)
    {
        lock (_sync)
        {
            if (_disposed) return;
            Detach();
            CancelRelease();
            SetActive(false);
            _media = media;
            media.Changed += OnMediaChanged;
            media.RemoteSpeechChanged += OnRemoteSpeechChanged;
            Update();
        }
    }

    private void OnPreferencesChanged(bool enabled, double volumePercent)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _enabled = enabled;
            _volume = (float)(volumePercent / 100);
            Update();
            _audio.SetDucking(_active, _volume);
        }
    }

    private void OnMediaChanged(GlobalMediaCoordinator media)
    {
        OnRemoteSpeechChanged();
    }

    private void OnRemoteSpeechChanged()
    {
        lock (_sync)
        {
            if (!_disposed) Update();
        }
    }

    private bool CanDuck => _enabled && _media is
    {
        State: GlobalMediaState.Connected,
        IsDeafened: false,
        CurrentVoice.IsAfk: false
    };

    private void Update()
    {
        if (!CanDuck)
        {
            CancelRelease();
            SetActive(false);
        }
        else if (_media!.HasRemoteSpeech)
        {
            CancelRelease();
            SetActive(true);
        }
        else if (_active && !_releasePending)
        {
            _releasePending = true;
            _releaseStarted = Stopwatch.GetTimestamp();
            _releaseTimer.Change(ReleaseDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnReleaseTimer(object? state)
    {
        lock (_sync)
        {
            if (_disposed || !_releasePending) return;
            var remaining = ReleaseDelay - Stopwatch.GetElapsedTime(_releaseStarted);
            if (remaining > TimeSpan.Zero)
            {
                _releaseTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            _releasePending = false;
            SetActive(CanDuck && _media!.HasRemoteSpeech);
        }
    }

    private void CancelRelease()
    {
        _releasePending = false;
        _releaseTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        _audio.SetDucking(active, _volume);
    }

    private void Detach()
    {
        if (_media is not { } media) return;
        media.Changed -= OnMediaChanged;
        media.RemoteSpeechChanged -= OnRemoteSpeechChanged;
        _media = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            DesktopAudioPreferences.OtherApplicationsDuckingChanged -= OnPreferencesChanged;
            Detach();
            _releaseTimer.Dispose();
        }

        _audio.Dispose();
    }
}
