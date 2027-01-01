using Microsoft.ML.OnnxRuntime;

namespace Rokat.Media.Audio;

/// <summary>Classifies local microphone speech with the bundled Silero VAD model without changing or retaining the microphone audio.</summary>
public sealed class MicrophoneSpeechDetector : IDisposable
{
    private const int ContextSamples = 64;
    private const int WindowSamples = 512;
    private const string ModelSha256 = "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3";
    private static string ModelPath => Path.Combine(AppContext.BaseDirectory, "models", "SileroVad", "silero_vad.onnx");

    private static readonly string[] InputNames = ["input", "state", "sr"];
    private static readonly string[] OutputNames = ["output", "stateN"];
    private readonly InferenceSession _session;
    private readonly RunOptions _runOptions;
    private readonly List<OrtValue> _owners = [];
    private readonly float[] _input = new float[ContextSamples + WindowSamples];
    private readonly float[] _stateA = new float[256];
    private readonly float[] _stateB = new float[256];
    private readonly float[] _output = new float[1];
    private readonly long[] _sampleRate = [16_000];
    private readonly OrtValue[] _inputsA;
    private readonly OrtValue[] _inputsB;
    private readonly OrtValue[] _outputsA;
    private readonly OrtValue[] _outputsB;
    private int _samples;
    private int _decimationPhase;
    private bool _bankB;
    private bool _voiceDetected;
    private float _speechThreshold = 0.5f;
    private bool _disposed;

    public MicrophoneSpeechDetector(string? modelPath = null)
    {
        var path = modelPath ?? ModelPath;
        _session = VoiceModelSession.Create(path, ModelSha256, "Silero VAD");
        try
        {
            _runOptions = new RunOptions();
            var input = Own(_input, [1, ContextSamples + WindowSamples]);
            var stateA = Own(_stateA, [2, 1, 128]);
            var stateB = Own(_stateB, [2, 1, 128]);
            var output = Own(_output, [1, 1]);
            var sampleRate = OrtValue.CreateTensorValueFromMemory(_sampleRate, []);
            _owners.Add(sampleRate);
            _inputsA = [input, stateA, sampleRate];
            _inputsB = [input, stateB, sampleRate];
            _outputsA = [output, stateB];
            _outputsB = [output, stateA];
            // Resolve kernels while the local check prepares, before measuring the input.
            for (var i = 0; i < 4; i++) RunWindow();
            Reset();
        }
        catch
        {
            foreach (var value in _owners) value.Dispose();
            _runOptions?.Dispose();
            _session.Dispose();
            throw;
        }
    }

    public float SpeechProbability { get; private set; }

    /// <summary>Accepts contiguous 48 kHz mono PCM; classification updates every 32 ms without delaying microphone delivery.</summary>
    public bool Process(ReadOnlySpan<float> samples, float speechThreshold = 0.5f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(speechThreshold) || speechThreshold is < 0.05f or > 0.95f)
            throw new ArgumentOutOfRangeException(nameof(speechThreshold));
        _speechThreshold = speechThreshold;
        foreach (var sample in samples)
        {
            // The upstream wrapper accepts 48 kHz by taking every third sample.
            // Keep the phase across native blocks and reset it only at stream boundaries.
            if (_decimationPhase == 0)
            {
                _input[ContextSamples + _samples++] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
                if (_samples == WindowSamples)
                {
                    RunWindow();
                    _samples = 0;
                }
            }

            _decimationPhase = (_decimationPhase + 1) % 3;
        }

        return _voiceDetected;
    }

    /// <summary>Starts a new classification epoch after a capture gap or a restarted local check.</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Array.Clear(_input);
        Array.Clear(_stateA);
        Array.Clear(_stateB);
        _samples = _decimationPhase = 0;
        _bankB = _voiceDetected = false;
        SpeechProbability = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var value in _owners) value.Dispose();
        _runOptions.Dispose();
        _session.Dispose();
    }

    private OrtValue Own(float[] buffer, long[] shape)
    {
        var value = OrtValue.CreateTensorValueFromMemory(buffer, shape);
        _owners.Add(value);
        return value;
    }

    private void RunWindow()
    {
        _session.Run(_runOptions, InputNames, _bankB ? _inputsB : _inputsA,
            OutputNames, _bankB ? _outputsB : _outputsA);
        _bankB = !_bankB;
        if (!float.IsFinite(_output[0]))
            throw new InvalidDataException("Silero VAD produced a non-finite speech probability.");
        SpeechProbability = Math.Clamp(_output[0], 0, 1);
        var threshold = _voiceDetected ? Math.Max(0.01f, _speechThreshold - 0.15f) : _speechThreshold;
        _voiceDetected = SpeechProbability >= threshold;
        _input.AsSpan(WindowSamples, ContextSamples).CopyTo(_input);
    }
}
