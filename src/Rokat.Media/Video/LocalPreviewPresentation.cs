namespace Rokat.Media.Video;

/// <summary>Reuses linked cancellation while a local capture and its preview share the same lifetime.</summary>
internal sealed class LocalPreviewPresentation(CancellationToken captureCancellation) : IDisposable
{
    private CancellationTokenSource? _cancellation;
    private CancellationToken _previewToken;

    public CancellationToken GetToken(CancellationToken previewToken)
    {
        if (_cancellation is not null && _previewToken == previewToken) return _cancellation.Token;

        _cancellation?.Dispose();
        _previewToken = previewToken;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(captureCancellation, previewToken);
        return _cancellation.Token;
    }

    public void Dispose()
    {
        _cancellation?.Dispose();
    }
}
