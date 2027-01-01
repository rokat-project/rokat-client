namespace Rokat.Media.Audio;

/// <summary>Mixes finite event cues alongside conversation audio with independent gain and deafen behavior.</summary>
public sealed partial class MiniAudioPlaybackMixer
{
    private readonly Dictionary<string, LocalSound> _sounds = new(StringComparer.Ordinal);
    private float _soundGain = 1f;

    /// <summary>Adjusts recorded application cues without changing voice or screen-audio playback.</summary>
    public void SetSoundGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(gain));
        lock (_sync)
        {
            ThrowIfDisposed();
            _soundGain = gain;
            foreach (var sound in _sounds.Values)
                sound.SetGain(_deafened && !sound.AudibleWhenDeafened ? 0 : gain);
        }
    }

    /// <summary>Decodes a short WAV into the shared playback format using MiniAudio's native decoder.</summary>
    public float[] DecodeSound(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_sync)
        {
            ThrowIfDisposed();
            using var input = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                var read = stream.Read(buffer);
                if (read == 0) break;
                if (input.Length + read > 32 * 1024 * 1024)
                    throw new InvalidDataException("An event sound WAV exceeds the supported size limit.");
                input.Write(buffer, 0, read);
            }

            var samples = _context.DecodeWav(input.GetBuffer().AsSpan(0, checked((int)input.Length)),
                _options.SampleRate, _options.Channels);
            var maximumSamples = checked(_options.SampleRate * _options.Channels * 6);
            if (samples.Length == 0 || samples.Length >= maximumSamples || samples.Length % _options.Channels != 0)
                throw new InvalidDataException(
                    "An event sound must contain complete audio frames shorter than six seconds.");
            return samples;
        }
    }

    /// <summary>Plays one finite recording per named lane through the limiter and AEC reference tap.</summary>
    public async Task PlaySoundAsync(string lane, float[] samples, bool audibleWhenDeafened,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(lane);
        ArgumentNullException.ThrowIfNull(samples);
        LocalSound sound;
        lock (_sync)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (_deafened && !audibleWhenDeafened) return;
            if (_options.SampleRate != 48_000)
                throw new InvalidOperationException("Recorded application sounds require a 48 kHz playback mixer.");
            if (_device is null) throw new InvalidOperationException("The playback mixer has not been started.");
            if (samples.Length == 0 || samples.Length % _options.Channels != 0)
                throw new ArgumentException("Sound samples must contain complete interleaved frames.", nameof(samples));
            if (_sounds.Remove(lane, out var previous)) previous.Dispose();
            if (_sounds.Count >= 9)
            {
                PublishSounds();
                return;
            }

            sound = new LocalSound(samples, audibleWhenDeafened, _options.Channels == 2,
                _deafened && !audibleWhenDeafened ? 0 : _soundGain);
            _sounds.Add(lane, sound);
            PublishSounds();
        }

        try
        {
            var deadline = TimeSpan.FromSeconds(samples.Length / (double)(_options.SampleRate * _options.Channels) + 2);
            await sound.Completion.Task.WaitAsync(deadline, cancellationToken).ConfigureAwait(false);
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_sounds.TryGetValue(lane, out var current) && ReferenceEquals(current, sound))
                {
                    _sounds.Remove(lane);
                    sound.Dispose();
                    PublishSounds();
                }
            }
        }
    }

    private void StopSoundsCore()
    {
        foreach (var sound in _sounds.Values) sound.Dispose();
        _sounds.Clear();
        PublishSounds();
    }

    private void PublishSounds() => Volatile.Write(ref _renderSounds, [.. _sounds.Values]);

    /// <summary>Tracks a finite immutable PCM buffer from the device callback without blocking playback.</summary>
    private sealed class LocalSound(float[] samples, bool audibleWhenDeafened, bool stereo, float gain) : IDisposable
    {
        private int _position;
        private int _disposed;
        private float _gain = stereo ? gain * 0.70710677f : gain;
        public bool AudibleWhenDeafened { get; } = audibleWhenDeafened;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SetGain(float value) => Volatile.Write(ref _gain, stereo ? value * 0.70710677f : value);

        public void Render(Span<float> destination)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var offset = Interlocked.Add(ref _position, destination.Length) - destination.Length;
            var count = Math.Min(destination.Length, samples.Length - offset);
            if (count > 0)
            {
                var gain = Volatile.Read(ref _gain);
                for (var i = 0; i < count; i++) destination[i] += samples[offset + i] * gain;
            }

            if (offset + count >= samples.Length) Completion.TrySetResult();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Completion.TrySetResult();
        }
    }
}
