using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Rokat.Media.Audio;

namespace Rokat.Platform.Windows.Audio;

/// <summary>Owns temporary Core Audio session volume changes on a dedicated MTA worker and restores them on release.</summary>
public sealed class WindowsOtherApplicationsAudioDucking : IOtherApplicationsAudioDucking
{
    private const int RefreshMilliseconds = 250;
    private const float VolumeTolerance = 0.0001f;
    private readonly Lock _sync = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread _worker;
    private readonly Action<Exception>? _reportFailure;
    private readonly Dictionary<SessionKey, DuckedSession> _sessions = [];
    private bool _active;
    private float _volume = 0.8f;
    private bool _disposed;
    private DateTimeOffset _lastFailureLog = DateTimeOffset.MinValue;

    public WindowsOtherApplicationsAudioDucking(Action<Exception>? reportFailure = null)
    {
        _reportFailure = reportFailure;
        _worker = new Thread(Run)
        {
            IsBackground = true,
            Name = "Rokat.AudioDucking"
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public void SetDucking(bool active, float volume)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, 1f);
        if (!float.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        lock (_sync)
        {
            if (_disposed) return;
            active &= volume < 1f;
            if (_active == active && _volume.Equals(volume)) return;
            _active = active;
            _volume = volume;
            _changed.Set();
        }
    }

    private void Run()
    {
        DuckingScan? scan = null;
        try
        {
            while (true)
            {
                bool active;
                float volume;
                lock (_sync)
                {
                    if (_disposed) break;
                    active = _active;
                    volume = _volume;
                }

                try
                {
                    if (active)
                    {
                        ApplyDucking(volume, scan ??= new DuckingScan());
                    }
                    else
                    {
                        scan = null;
                        RestoreAll();
                    }
                }
                catch (Exception error)
                {
                    ReportFailure(error);
                }
                finally
                {
                    scan?.Clear();
                }

                _changed.WaitOne(active ? RefreshMilliseconds : Timeout.Infinite);
            }
        }
        finally
        {
            RestoreAll();
            _changed.Dispose();
        }
    }

    private void ApplyDucking(float volume, DuckingScan scan)
    {
        foreach (var session in _sessions.Values)
            try
            {
                session.Apply(volume);
            }
            catch (Exception error)
            {
                ReportFailure(error);
            }

        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var activeDevices = scan.ActiveDevices;
        var enumeratedDevices = scan.EnumeratedDevices;
        var observed = scan.Observed;
        for (int deviceIndex = 0, deviceCount = devices.Count; deviceIndex < deviceCount; deviceIndex++)
            try
            {
                using var device = devices[deviceIndex];
                var deviceId = device.ID;
                activeDevices.Add(deviceId);
                var sessions = device.AudioSessionManager.Sessions;
                var count = sessions.Count;
                for (var sessionIndex = 0; sessionIndex < count; sessionIndex++)
                    DiscoverSession(sessions, sessionIndex, deviceId, observed, volume);
                enumeratedDevices.Add(deviceId);
            }
            catch (Exception error)
            {
                ReportFailure(error);
            }

        foreach (var key in _sessions.Keys) scan.MarkIfStale(key);
        foreach (var key in scan.Stale)
        {
            RestoreAndRelease(_sessions[key]);
            _sessions.Remove(key);
        }
    }

    /// <summary>Keeps reusable scan collections on the ducking worker while ducking is active.</summary>
    private sealed class DuckingScan
    {
        public HashSet<string> ActiveDevices { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EnumeratedDevices { get; } = new(StringComparer.Ordinal);
        public HashSet<SessionKey> Observed { get; } = [];
        public List<SessionKey> Stale { get; } = [];

        public void MarkIfStale(SessionKey key)
        {
            // Keep a session when its device was present but enumeration failed.
            if (!ActiveDevices.Contains(key.DeviceId) ||
                (EnumeratedDevices.Contains(key.DeviceId) && !Observed.Contains(key)))
                Stale.Add(key);
        }

        public void Clear()
        {
            ActiveDevices.Clear();
            EnumeratedDevices.Clear();
            Observed.Clear();
            Stale.Clear();
        }
    }

    private void DiscoverSession(SessionCollection sessions, int index, string deviceId,
        HashSet<SessionKey> observed, float volume)
    {
        AudioSessionControl? control = null;
        try
        {
            control = sessions[index];
            if (control.GetProcessID == (uint)Environment.ProcessId ||
                control.State == AudioSessionState.AudioSessionStateExpired) return;
            var key = new SessionKey(deviceId, control.GetSessionInstanceIdentifier);
            observed.Add(key);
            if (_sessions.ContainsKey(key)) return;
            var session = new DuckedSession(control);
            _sessions.Add(key, session);
            control = null;
            session.Apply(volume);
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
        finally
        {
            if (control is not null) Release(control);
        }
    }

    private void RestoreAll()
    {
        foreach (var session in _sessions.Values) RestoreAndRelease(session);
        _sessions.Clear();
    }

    private void RestoreAndRelease(DuckedSession session)
    {
        try
        {
            session.Restore();
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
        finally
        {
            Release(session.Control);
        }
    }

    private void Release(AudioSessionControl resource)
    {
        try
        {
            resource.Dispose();
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    private void ReportFailure(Exception error)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastFailureLog < TimeSpan.FromSeconds(30)) return;
        _lastFailureLog = now;
        _reportFailure?.Invoke(error);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _changed.Set();
        }

        if (!_worker.Join(TimeSpan.FromSeconds(2)))
            _reportFailure?.Invoke(
                new TimeoutException("Audio ducking cleanup is waiting for the Windows audio service."));
    }

    private readonly record struct SessionKey(string DeviceId, string InstanceId);

    /// <summary>Keeps a session's normal volume and distinguishes external mixer edits from our attenuation.</summary>
    private sealed class DuckedSession(AudioSessionControl control)
    {
        public AudioSessionControl Control { get; } = control;
        private float _normalVolume = control.SimpleAudioVolume.Volume;
        private float? _appliedVolume;

        public void Apply(float factor)
        {
            var current = Control.SimpleAudioVolume.Volume;
            if (_appliedVolume is { } applied && Math.Abs(current - applied) > VolumeTolerance)
                _normalVolume = current;
            var target = _normalVolume * factor;
            if (Math.Abs(current - target) > VolumeTolerance)
                Control.SimpleAudioVolume.Volume = target;
            _appliedVolume = target;
        }

        public void Restore()
        {
            if (_appliedVolume is not { } applied) return;
            var current = Control.SimpleAudioVolume.Volume;
            // A mixer edit after the last refresh belongs to the user and must survive cleanup.
            if (Math.Abs(current - applied) <= VolumeTolerance &&
                Math.Abs(current - _normalVolume) > VolumeTolerance)
                Control.SimpleAudioVolume.Volume = _normalVolume;
        }
    }
}
