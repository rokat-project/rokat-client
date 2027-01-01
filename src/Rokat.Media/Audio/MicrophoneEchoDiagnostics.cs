using System.Diagnostics;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

public enum MicrophoneEchoCheckStage
{
    Idle,
    Preparing,
    Measuring,
    Complete
}

public enum MicrophoneEchoCheckIssue
{
    None,
    NoPlaybackReference,
    NoAcousticReturn,
    SpeechDetected,
    CaptureDiscontinuity,
    InsufficientSignal,
    ProcessingUnavailable,
    LowSuppression
}

public sealed record MicrophoneEchoCheckSnapshot(
    MicrophoneEchoCheckStage Stage,
    double SecondsRemaining,
    float? EchoDelayMilliseconds,
    float? EchoReductionDb,
    float? Correlation,
    bool EchoCancellationEnabled,
    MicrophoneEchoCheckIssue Issue);

/// <summary>Measures a bounded local probe against actual rendered PCM and AEC-only microphone PCM, off the UI thread.</summary>
public sealed class MicrophoneEchoDiagnostics
{
    private const int Rate = 4_000;
    private const int Decimation = 48_000 / Rate;
    private const int Capacity = Rate * 6;
    private const double DurationSeconds = 5;
    private readonly Lock _sync = new();
    private float[] _reference = [];
    private float[] _input = [];
    private float[] _output = [];
    private int _referenceCount;
    private int _inputCount;
    private long _started;
    private double _referenceStart;
    private double _inputStart;
    private int _generation;
    private bool _analyzing;
    private bool _hasAecSamples;
    private double _speechSeconds;
    private bool _discontinuity;
    private uint _random = 0x7a531bc9;
    private float _lowPass;
    private int _probeSamples;
    private MicrophoneEchoCheckSnapshot _snapshot = Empty;

    private static MicrophoneEchoCheckSnapshot Empty => new(MicrophoneEchoCheckStage.Idle, 0, null, null, null, false,
        MicrophoneEchoCheckIssue.None);

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _snapshot.Stage is MicrophoneEchoCheckStage.Preparing or MicrophoneEchoCheckStage.Measuring;
            }
        }
    }

    public void Start(bool echoCancellationEnabled)
    {
        lock (_sync)
        {
            _generation++;
            _reference = new float[Capacity];
            _input = new float[Capacity];
            _output = new float[Capacity];
            _referenceCount = _inputCount = _probeSamples = 0;
            _random = 0x7a531bc9;
            _lowPass = 0;
            _analyzing = _discontinuity = _hasAecSamples = false;
            _speechSeconds = 0;
            _started = Stopwatch.GetTimestamp();
            _snapshot = new MicrophoneEchoCheckSnapshot(MicrophoneEchoCheckStage.Preparing, DurationSeconds, null, null,
                null,
                echoCancellationEnabled, MicrophoneEchoCheckIssue.None);
        }
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _generation++;
            _snapshot = Empty;
            if (!_analyzing)
            {
                Array.Clear(_reference);
                Array.Clear(_input);
                Array.Clear(_output);
            }

            _reference = _input = _output = [];
            _analyzing = false;
        }
    }

    public MicrophoneEchoCheckSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return _snapshot;
        }
    }

    /// <summary>Fills a moderate, band-limited probe with soft edges; output volume remains under user control.</summary>
    public void FillProbe(Span<float> destination)
    {
        lock (_sync)
        {
            destination.Clear();
            if (!IsRunning || _analyzing) return;
            for (var i = 0; i < destination.Length; i++, _probeSamples++)
            {
                var seconds = _probeSamples / 48_000d;
                if (seconds >= 4) continue;
                _random ^= _random << 13;
                _random ^= _random >> 17;
                _random ^= _random << 5;
                var white = (_random / (float)uint.MaxValue * 2 - 1) * 0.12f;
                _lowPass += 0.18f * (white - _lowPass);
                var ramp = (float)Math.Clamp(Math.Min(seconds / 0.05, (4 - seconds) / 0.05), 0, 1);
                destination[i] = _lowPass * ramp;
            }
        }
    }

    public void ObservePlayback(AudioFrame frame)
    {
        lock (_sync)
        {
            if (!IsRunning || _analyzing || frame.SampleRate != 48_000) return;
            if (_referenceCount == 0)
                _referenceStart = Stopwatch.GetElapsedTime(_started).TotalSeconds -
                                  frame.Samples.Length / (double)frame.Channels / 48_000;
            var samples = frame.Samples.Span;
            for (var i = 0;
                 i + Decimation * frame.Channels <= samples.Length && _referenceCount < Capacity;
                 i += Decimation * frame.Channels)
            {
                float sum = 0;
                for (var j = 0; j < Decimation * frame.Channels; j++) sum += samples[i + j];
                _reference[_referenceCount++] = sum / (Decimation * frame.Channels);
            }
        }
    }

    public void ObserveMicrophone(ReadOnlySpan<float> input, ReadOnlySpan<float> echoCancelled,
        bool voiceDetected, bool discontinuity, bool hasAecSamples)
    {
        lock (_sync)
        {
            if (!IsRunning || _analyzing) return;
            if (_inputCount == 0)
                _inputStart = Stopwatch.GetElapsedTime(_started).TotalSeconds - input.Length / 48_000d;
            if (voiceDetected) _speechSeconds += input.Length / 48_000d;
            _discontinuity |= discontinuity;
            _hasAecSamples |= hasAecSamples;
            for (var i = 0; i + Decimation <= input.Length && _inputCount < Capacity; i += Decimation)
            {
                float raw = 0, processed = 0;
                for (var j = 0; j < Decimation; j++)
                {
                    raw += input[i + j];
                    if (hasAecSamples) processed += echoCancelled[i + j];
                }

                _input[_inputCount] = raw / Decimation;
                _output[_inputCount++] = processed / Decimation;
            }

            var elapsed = Stopwatch.GetElapsedTime(_started).TotalSeconds;
            _snapshot = _snapshot with
            {
                Stage = elapsed < 1 ? MicrophoneEchoCheckStage.Preparing : MicrophoneEchoCheckStage.Measuring,
                SecondsRemaining = Math.Ceiling(Math.Max(0, DurationSeconds - elapsed))
            };
            if (elapsed < DurationSeconds) return;
            _analyzing = true;
            var generation = _generation;
            var reference = _reference;
            var rawInput = _input;
            var output = _output;
            var referenceCount = _referenceCount;
            var inputCount = _inputCount;
            var offset = _inputStart - _referenceStart;
            var snapshot = _snapshot;
            var initialIssue = _discontinuity ? MicrophoneEchoCheckIssue.CaptureDiscontinuity
                : _speechSeconds >= 0.3 ? MicrophoneEchoCheckIssue.SpeechDetected
                : !_hasAecSamples && snapshot.EchoCancellationEnabled ? MicrophoneEchoCheckIssue.ProcessingUnavailable
                : MicrophoneEchoCheckIssue.None;
            _ = Task.Run(() =>
            {
                MicrophoneEchoCheckSnapshot result;
                try
                {
                    result = Analyze(reference, rawInput, output, referenceCount, inputCount, offset, snapshot,
                        initialIssue);
                }
                catch (Exception)
                {
                    result = snapshot with
                    {
                        Stage = MicrophoneEchoCheckStage.Complete,
                        SecondsRemaining = 0,
                        Issue = MicrophoneEchoCheckIssue.ProcessingUnavailable
                    };
                }
                finally
                {
                    Array.Clear(reference);
                    Array.Clear(rawInput);
                    Array.Clear(output);
                }

                lock (_sync)
                {
                    if (generation != _generation) return;

                    _snapshot = result;
                    _reference = _input = _output = [];
                    _analyzing = false;
                }
            });
        }
    }

    private static MicrophoneEchoCheckSnapshot Analyze(float[] reference, float[] input, float[] output,
        int referenceCount, int inputCount, double offset, MicrophoneEchoCheckSnapshot snapshot,
        MicrophoneEchoCheckIssue issue)
    {
        snapshot = snapshot with { Stage = MicrophoneEchoCheckStage.Complete, SecondsRemaining = 0, Issue = issue };
        if (issue != MicrophoneEchoCheckIssue.None) return snapshot;
        if (referenceCount < Rate * 2 || Energy(reference, Rate, Math.Min(referenceCount, Rate * 4)) < 0.000001)
            return snapshot with { Issue = MicrophoneEchoCheckIssue.NoPlaybackReference };
        if (inputCount < Rate * 3) return snapshot with { Issue = MicrophoneEchoCheckIssue.InsufficientSignal };
        var best = 0d;
        var bestLag = 0;
        var minLag = (int)Math.Round(-offset * Rate);
        var maxLag = minLag + Rate * 3 / 4;
        for (var lag = minLag; lag <= maxLag; lag += 2)
        {
            double dot = 0, inputEnergy = 0, referenceEnergy = 0;
            var begin = Math.Max(Rate, -lag);
            var end = Math.Min(Math.Min(referenceCount, Rate * 4), inputCount - lag);
            if (end - begin < Rate * 2) continue;
            for (var i = begin; i < end; i += 4)
            {
                var x = reference[i];
                var y = input[i + lag];
                dot += x * y;
                inputEnergy += y * y;
                referenceEnergy += x * x;
            }

            var correlation = Math.Abs(dot) / Math.Sqrt(Math.Max(1e-24, inputEnergy * referenceEnergy));
            if (correlation <= best) continue;
            best = correlation;
            bestLag = lag;
        }

        if (best < 0.2)
            return snapshot with { Correlation = (float)best, Issue = MicrophoneEchoCheckIssue.NoAcousticReturn };
        var start = Math.Max(Rate, Rate + bestLag);
        var finish = Math.Min(inputCount, Rate * 4 + bestLag);
        var rawEnergy = Energy(input, start, finish);
        var processedEnergy = Energy(output, start, finish);
        var reduction = snapshot.EchoCancellationEnabled
            ? (float?)Math.Clamp(10 * Math.Log10(Math.Max(1e-12, rawEnergy) / Math.Max(1e-12, processedEnergy)), -30,
                60)
            : null;
        return snapshot with
        {
            EchoDelayMilliseconds = (float)Math.Clamp((offset + bestLag / (double)Rate) * 1_000, 0, 750),
            EchoReductionDb = reduction,
            Correlation = (float)best,
            Issue = reduction is < 6 ? MicrophoneEchoCheckIssue.LowSuppression : MicrophoneEchoCheckIssue.None
        };
    }

    private static double Energy(float[] samples, int start, int end)
    {
        double sum = 0;
        start = Math.Clamp(start, 0, samples.Length);
        end = Math.Clamp(end, start, samples.Length);
        for (var i = start; i < end; i++) sum += samples[i] * samples[i];
        return sum / Math.Max(1, end - start);
    }
}
