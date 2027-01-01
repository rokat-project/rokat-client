namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks actual background tasks through completion, including replaced typing sends.</summary>
internal sealed class BackgroundOperationScope
{
    private readonly HashSet<Task> _tasks = [];
    public Lock Gate { get; } = new();

    public void Start(Func<Task> operation, CancellationToken lifetime, Action<Exception> report)
    {
        // Drain waits for the handler as well as the worker. A handled cancellation or
        // failure must not interrupt disposal of unrelated resources.
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (lifetime.IsCancellationRequested) return;
            _tasks.Add(retired.Task);
        }

        // History can enter the coordinator, whose notification callbacks also register work here.
        // Register before invoking the delegate so shutdown sees even a synchronously blocked start.
        var task = Task.CompletedTask;
        try { task = operation(); }
        finally { _ = RetireAsync(task, retired, report, lifetime); }
    }

    private async Task RetireAsync(Task task, TaskCompletionSource retired, Action<Exception> report,
        CancellationToken lifetime)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { report(error); }
        finally
        {
            lock (Gate) _tasks.Remove(retired.Task);
            retired.SetResult();
        }
    }

    public Task DrainAsync()
    {
        lock (Gate) return Task.WhenAll(_tasks.ToArray());
    }
}
