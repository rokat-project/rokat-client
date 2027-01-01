using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Schedules non-overlapping installation intent refreshes on the UI thread.</summary>
internal sealed class BotIntentPoller : IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Func<bool> _canPoll;
    private readonly Func<Task> _poll;
    private readonly Action<Exception> _onError;
    private bool _polling;

    public BotIntentPoller(Func<bool> canPoll, Func<Task> poll, Action<Exception> onError)
    {
        _canPoll = canPoll;
        _poll = poll;
        _onError = onError;
        _timer.Tick += OnTick;
    }

    public void Start() => _timer.Start();
    public void Stop() => _timer.Stop();

    private void OnTick(object? sender, EventArgs _) =>
        UiEvent.Observe(PollAsync());

    private async Task PollAsync()
    {
        if (_polling || !_canPoll()) return;
        _polling = true;
        try { await _poll(); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { _onError(exception); }
        finally { _polling = false; }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
