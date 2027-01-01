namespace Rokat.Media.Audio;

/// <summary>Prepares DPDFNet2 FP32 away from audio callbacks and disposes late results after its owner has closed.</summary>
internal sealed class DpdfNetPreparation : IDisposable
{
    private readonly Lock _sync = new();
    private DpdfNetNoiseSuppressor? _prepared;
    private bool _loading;
    private bool _hasModel;
    private AudioProcessingFailure? _failure;
    private bool _disposed;

    public void Request()
    {
        lock (_sync)
        {
            if (_disposed || _loading || _hasModel) return;
            _loading = true;
            _failure = null;
        }

        _ = Task.Run(Prepare);
    }

    public DpdfNetNoiseSuppressor? TakeReady(out bool failed)
    {
        lock (_sync)
        {
            failed = _failure is not null;
            var result = _prepared;
            _prepared = null;
            return result;
        }
    }

    public AudioProcessingFailure? Failure
    {
        get
        {
            lock (_sync)
            {
                return _failure;
            }
        }
    }

    public void MarkFailed(Exception error)
    {
        lock (_sync)
        {
            _failure = AudioProcessingFailure.FromException(error, AudioProcessingFailureStage.Enhancer);
            _hasModel = false;
        }
    }

    private void Prepare()
    {
        DpdfNetNoiseSuppressor? model = null;
        try
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
            }

            model = new DpdfNetNoiseSuppressor();
        }
        catch (Exception error)
        {
            // The audio worker reports Unavailable; no exception escapes an unobserved task.
            lock (_sync)
            {
                _failure = AudioProcessingFailure.FromException(error, AudioProcessingFailureStage.Preparation);
            }
        }
        finally
        {
            lock (_sync)
            {
                _loading = false;
                if (!_disposed && model is not null)
                {
                    _prepared = model;
                    _hasModel = true;
                    model = null;
                }
            }

            model?.Dispose();
        }
    }

    public void Dispose()
    {
        DpdfNetNoiseSuppressor? model;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            model = _prepared;
            _prepared = null;
        }

        model?.Dispose();
    }
}
