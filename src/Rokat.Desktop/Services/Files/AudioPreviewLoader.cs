using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Services.Files;

/// <summary>Follows a visible audio reference and releases its artwork on recycling, access loss or cache reset.</summary>
internal sealed class AudioPreviewLoader(Action<AudioPreview?> show)
{
    private Func<CancellationToken, Task<AudioPreview>>? _read;
    private CancellationTokenSource? _request;
    private AudioPreview? _current;

    public void Update(Func<CancellationToken, Task<AudioPreview>>? read)
    {
        if (_read == read) return;
        if (_read is not null)
        {
            ClientCache.Shared.Clearing -= Clear;
            ClientCache.Shared.Cleared -= Start;
        }

        _read = read;
        Clear();
        if (read is null) return;
        ClientCache.Shared.Clearing += Clear;
        ClientCache.Shared.Cleared += Start;
        Start();
    }

    private void Clear()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        if (_current is not { } previous) return;
        _current = null;
        try
        {
            show(null);
        }
        finally
        {
            previous.Dispose();
        }
    }

    private void Start()
    {
        if (_read is not { } read || ClientCache.Shared.IsClearing || _request is not null || _current is not null)
            return;
        _request = new CancellationTokenSource();
        _ = LoadAsync(read, _request);
    }

    private async Task LoadAsync(Func<CancellationToken, Task<AudioPreview>> read, CancellationTokenSource request)
    {
        try
        {
            AudioPreview result;
            try
            {
                result = await read(request.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Optional tags must not disable playback or replace the original name with an error.
                return;
            }

            if (request != _request || request.IsCancellationRequested || ClientCache.Shared.IsClearing)
            {
                result.Dispose();
                return;
            }

            _current = result;
            show(result);
        }
        finally
        {
            if (request == _request) _request = null;
            request.Dispose();
        }
    }
}
