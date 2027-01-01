using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coalesces proposal reads and retries transient failures while review access remains valid.</summary>
internal sealed class BotProposalRefresh
{
    private CancellationTokenSource? _active;
    private bool _queued;

    public bool Queue()
    {
        _queued = true;
        return _active is null;
    }

    public void Cancel()
    {
        _queued = false;
        _active?.Cancel();
    }

    public async Task RunAsync(CancellationToken lifetime, Func<bool> canReview,
        Func<CancellationToken, Task<IReadOnlyList<BotInstallationDto>>> read,
        Action<IReadOnlyList<BotInstallationDto>> apply, Action<Exception> log)
    {
        // Access may return before a cancelled HTTP call finishes. Keep the new request for a fresh token.
        while (_queued && !lifetime.IsCancellationRequested && canReview())
        {
            using var request = _active = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            try
            {
                var retries = 0;
                while (_queued && !request.IsCancellationRequested && canReview())
                {
                    _queued = false;
                    try
                    {
                        var installations = await read(request.Token);
                        if (!_queued && !request.IsCancellationRequested && canReview())
                            apply(installations);
                        retries = 0;
                    }
                    catch (AppApiException error) when (error.StatusCode is 401 or 403)
                    {
                        if (!request.IsCancellationRequested) apply([]);
                    }
                    catch (AppApiException error) when (retries < 2 && (error.StatusCode is >= 500 or 429 ||
                               error.Code is AppApiError.Unreachable or AppApiError.Timeout))
                    {
                        retries++;
                        await Task.Delay(error.RetryAfter ?? TimeSpan.FromSeconds(retries * 2), request.Token);
                        _queued = true;
                    }
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error) { log(error); }
            finally { _active = null; }
        }
    }
}
