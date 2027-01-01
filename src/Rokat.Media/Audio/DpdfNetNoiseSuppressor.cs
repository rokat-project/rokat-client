using System.Globalization;
using System.Numerics;
using Microsoft.ML.OnnxRuntime;

namespace Rokat.Media.Audio;

/// <summary>
/// Runs the bundled DPDFNet 48 kHz HR streaming graphs with the official Vorbis STFT,
/// metadata-initialized recurrent state and time-aligned attenuation-limit mixing.
/// DPDFNet2 is bundled with the client; the laboratory supplies the optional DPDFNet8 asset.
/// </summary>
public sealed class DpdfNetNoiseSuppressor : IDisposable
{
    private const int SampleRate = 48_000;
    private const int HopSamples = 480;
    public const int CaptureSamples = HopSamples;
    public const int LatencySamples = 5 * HopSamples;
    private const int WindowSamples = 960;
    private const int FrequencyBins = WindowSamples / 2 + 1;

    private const int SpectrumValues = FrequencyBins * 2;

    // The official package's apply_attn_limit delays the noisy spectrum by four frames.
    // One more hop is needed by causal analysis/synthesis with 50% window overlap.
    private const int ModelDelayFrames = 4;
    private static readonly string[] InputNames = ["spec", "state_in"];
    private static readonly string[] OutputNames = ["spec_e", "state_out"];
    private readonly InferenceSession _session;
    private readonly RunOptions _runOptions;
    private readonly List<OrtValue> _owners = [];
    private readonly OrtValue[] _inputsA = new OrtValue[2];
    private readonly OrtValue[] _inputsB = new OrtValue[2];
    private readonly OrtValue[] _outputsA = new OrtValue[2];
    private readonly OrtValue[] _outputsB = new OrtValue[2];
    private readonly float[] _initialState;
    private readonly float[] _stateA;
    private readonly float[] _stateB;
    private readonly float[] _window = new float[WindowSamples];
    private readonly float[] _analysis = new float[WindowSamples];
    private readonly float[] _overlap = new float[WindowSamples];
    private readonly Complex[] _transform = new Complex[WindowSamples];
    private readonly DpdfNetFourierTransform _fourier = new();
    private readonly float[] _spectrum = new float[SpectrumValues];
    private readonly float[] _enhanced = new float[SpectrumValues];
    private readonly float[] _noisyHistory = new float[ModelDelayFrames * SpectrumValues];
    private float _noisyMix;
    private bool _bankB;
    private int _historyPosition;
    private bool _disposed;

    public DpdfNetNoiseSuppressor(DpdfNetModel model = DpdfNetModel.DpdfNet2,
        double attenuationLimitDb = 12)
    {
        if (!Enum.IsDefined(model)) throw new ArgumentOutOfRangeException(nameof(model));
        SetAttenuationLimitDb(attenuationLimitDb);
        _session = CreateSession(model);
        try
        {
            _runOptions = new RunOptions();
            ValidateSignature(model);
            _initialState = ReadInitialState(_session.ModelMetadata.CustomMetadataMap);
            _stateA = new float[_initialState.Length];
            _stateB = new float[_initialState.Length];
            long[] spectrumShape = [1, 1, FrequencyBins, 2];
            long[] stateShape = [_initialState.Length];
            _inputsA[0] = _inputsB[0] = Own(_spectrum, spectrumShape);
            _outputsA[0] = _outputsB[0] = Own(_enhanced, spectrumShape);
            _inputsA[1] = _outputsB[1] = Own(_stateA, stateShape);
            _inputsB[1] = _outputsA[1] = Own(_stateB, stateShape);
            for (var index = 0; index < WindowSamples; index++)
            {
                var sine = Math.Sin(Math.PI * (index + 0.5) / WindowSamples);
                _window[index] = (float)Math.Sin(0.5 * Math.PI * sine * sine);
            }

            Reset();
            // Resolve ORT kernels and FFT cold paths before admitting measured PCM.
            var silence = new float[HopSamples];
            for (var index = 0; index < 4; index++) Process(silence);
            Reset();
        }
        catch
        {
            foreach (var owner in _owners) owner.Dispose();
            _runOptions?.Dispose();
            _session.Dispose();
            throw;
        }
    }

    public static string GetModelPath(DpdfNetModel model)
    {
        return Path.Combine(AppContext.BaseDirectory,
            "models", "DPDFNet", model switch
            {
                DpdfNetModel.DpdfNet2 => "dpdfnet2_48khz_hr.onnx",
                DpdfNetModel.DpdfNet8 => "dpdfnet8_48khz_hr.onnx",
                _ => throw new ArgumentOutOfRangeException(nameof(model))
            });
    }

    public static string GetModelSha256(DpdfNetModel model)
    {
        return model switch
        {
            DpdfNetModel.DpdfNet2 => DpdfNetModelHashes.DpdfNet2,
            DpdfNetModel.DpdfNet8 => DpdfNetModelHashes.DpdfNet8,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        };
    }

    /// <summary>Processes exactly one 10 ms mono float block without retaining the caller's memory.</summary>
    public void Process(Span<float> samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length != HopSamples)
            throw new ArgumentException("DPDFNet requires one 480-sample mono 48 kHz block.", nameof(samples));
        var noisyMix = Volatile.Read(ref _noisyMix);
        for (var index = 0; index < samples.Length; index++)
        {
            if (!float.IsFinite(samples[index]))
                throw new InvalidDataException("DPDFNet received non-finite microphone samples.");
            _analysis[HopSamples + index] = samples[index];
        }

        for (var index = 0; index < WindowSamples; index++)
            _transform[index] = new Complex(_analysis[index] * _window[index], 0);
        _fourier.Forward(_transform);
        for (var bin = 0; bin < FrequencyBins; bin++)
        {
            _spectrum[2 * bin] = (float)_transform[bin].Real;
            _spectrum[2 * bin + 1] = (float)_transform[bin].Imaginary;
        }

        _session.Run(_runOptions, InputNames, _bankB ? _inputsB : _inputsA,
            OutputNames, _bankB ? _outputsB : _outputsA);
        _bankB = !_bankB;
        var historyOffset = _historyPosition * SpectrumValues;
        for (var bin = 0; bin < FrequencyBins; bin++)
        {
            var realIndex = 2 * bin;
            var imaginaryIndex = realIndex + 1;
            var real = noisyMix * _noisyHistory[historyOffset + realIndex] + (1 - noisyMix) * _enhanced[realIndex];
            var imaginary = noisyMix * _noisyHistory[historyOffset + imaginaryIndex] +
                            (1 - noisyMix) * _enhanced[imaginaryIndex];
            if (!float.IsFinite(real) || !float.IsFinite(imaginary))
                throw new InvalidDataException("DPDFNet produced a non-finite spectrum.");
            // DC and Nyquist have no imaginary component in a real inverse FFT.
            _transform[bin] = new Complex(real, bin is 0 or FrequencyBins - 1 ? 0 : imaginary);
        }

        _spectrum.CopyTo(_noisyHistory.AsSpan(historyOffset, SpectrumValues));
        _historyPosition = (_historyPosition + 1) % ModelDelayFrames;
        for (var bin = 1; bin < FrequencyBins - 1; bin++)
            _transform[WindowSamples - bin] = Complex.Conjugate(_transform[bin]);
        _fourier.Inverse(_transform);
        for (var index = 0; index < WindowSamples; index++)
            _overlap[index] += (float)(_transform[index].Real * _window[index]);
        _overlap.AsSpan(0, HopSamples).CopyTo(samples);
        _overlap.AsSpan(HopSamples, HopSamples).CopyTo(_overlap);
        _overlap.AsSpan(HopSamples).Clear();
        _analysis.AsSpan(HopSamples, HopSamples).CopyTo(_analysis);
    }

    /// <summary>Changes aligned spectral mixing at the next block without reloading or resetting the model.</summary>
    public void SetAttenuationLimitDb(double attenuationLimitDb)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (double.IsNaN(attenuationLimitDb) || attenuationLimitDb < 0)
            throw new ArgumentOutOfRangeException(nameof(attenuationLimitDb),
                "The attenuation limit must be non-negative; positive infinity means no limit.");
        Volatile.Write(ref _noisyMix, (float)Math.Pow(10, -attenuationLimitDb / 20));
    }

    /// <summary>Restores the graph's normalizer seeds and erases all PCM, spectrum and recurrent history.</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _initialState.CopyTo(_stateA, 0);
        _initialState.CopyTo(_stateB, 0);
        Array.Clear(_analysis);
        Array.Clear(_overlap);
        Array.Clear(_transform);
        Array.Clear(_spectrum);
        Array.Clear(_enhanced);
        Array.Clear(_noisyHistory);
        _historyPosition = 0;
        _bankB = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var owner in _owners) owner.Dispose();
        _runOptions.Dispose();
        _session.Dispose();
    }

    private OrtValue Own(float[] buffer, long[] shape)
    {
        var value = OrtValue.CreateTensorValueFromMemory(buffer, shape);
        _owners.Add(value);
        return value;
    }

    private static InferenceSession CreateSession(DpdfNetModel model)
    {
        var path = GetModelPath(model);
        return VoiceModelSession.Create(path, GetModelSha256(model), model.ToString());
    }

    private void ValidateSignature(DpdfNetModel model)
    {
        var meta = _session.ModelMetadata.CustomMetadataMap;
        // The pinned official eight-block asset retains the two-block profile label.
        // The SHA-256 and distinct recurrent state size identify the actual variant.
        var profile = Required(meta, "profile");
        if (profile is not ("dpdfnet2_48khz_hr" or "dpdfnet8_48khz_hr") ||
            RequiredInt(meta, "sample_rate") != SampleRate ||
            RequiredInt(meta, "n_fft") != WindowSamples || RequiredInt(meta, "hop_length") != HopSamples ||
            RequiredInt(meta, "window_length") != WindowSamples || Required(meta, "window_type") != "vorbis" ||
            Required(meta, "normalized") != "0" || RequiredInt(meta, "freq_bins") != FrequencyBins)
            throw new InvalidDataException("The DPDFNet model has an unsupported streaming/STFT profile.");
        var stateSize = RequiredInt(meta, "state_size");
        var expectedStateSize = model == DpdfNetModel.DpdfNet2 ? 56_436 : 90_228;
        if (stateSize != expectedStateSize || _session.InputMetadata.Count != 2 || _session.OutputMetadata.Count != 2)
            throw new InvalidDataException("Unexpected DPDFNet graph signature.");
        foreach (var (name, dimensions, input) in new (string, int[], bool)[]
                 {
                     ("spec", [1, 1, FrequencyBins, 2], true), ("state_in", [stateSize], true),
                     ("spec_e", [1, 1, FrequencyBins, 2], false), ("state_out", [stateSize], false)
                 })
        {
            var metadata = input ? _session.InputMetadata : _session.OutputMetadata;
            if (!metadata.TryGetValue(name, out var node) || node.ElementType != typeof(float) ||
                !node.Dimensions.SequenceEqual(dimensions))
                throw new InvalidDataException($"Unexpected DPDFNet tensor signature: {name}.");
        }
    }

    private static float[] ReadInitialState(IReadOnlyDictionary<string, string> meta)
    {
        var state = new float[RequiredInt(meta, "state_size")];
        var erbLength = RequiredInt(meta, "erb_norm_state_size");
        var specLength = RequiredInt(meta, "spec_norm_state_size");
        if (erbLength <= 0 || specLength <= 0 || (long)erbLength + specLength > state.Length)
            throw new InvalidDataException("Invalid DPDFNet normalizer state lengths.");
        FillInitialState(meta, "erb_norm_init", state.AsSpan(0, erbLength));
        FillInitialState(meta, "spec_norm_init", state.AsSpan(erbLength, specLength));
        return state;
    }

    private static void FillInitialState(IReadOnlyDictionary<string, string> meta, string name, Span<float> destination)
    {
        var values = Required(meta, name).Split(',');
        if (values.Length != destination.Length)
            throw new InvalidDataException($"DPDFNet metadata has an incorrect {name} length.");
        for (var index = 0; index < destination.Length; index++)
        {
            if (!float.TryParse(values[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !float.IsFinite(value))
                throw new InvalidDataException($"DPDFNet metadata contains an invalid {name} value.");
            destination[index] = value;
        }
    }

    private static string Required(IReadOnlyDictionary<string, string> meta, string name)
    {
        return meta.TryGetValue(name, out var value)
            ? value
            : throw new InvalidDataException($"Missing DPDFNet metadata: {name}.");
    }

    private static int RequiredInt(IReadOnlyDictionary<string, string> meta, string name)
    {
        return int.TryParse(Required(meta, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException($"Invalid DPDFNet integer metadata: {name}.");
    }
}
