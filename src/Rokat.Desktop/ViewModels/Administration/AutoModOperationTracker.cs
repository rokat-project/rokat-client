namespace Rokat.Desktop.ViewModels.Administration;

internal enum AutoModOperation
{
    Loading,
    Rule,
    Journal,
    Export
}

/// <summary>Tracks independent operations and defers refresh until rule and journal work completes.</summary>
internal sealed class AutoModOperationTracker
{
    private readonly Lock _gate = new();
    private readonly HashSet<AutoModOperation> _active = [];
    private bool _refreshPending;

    internal bool Any { get { lock (_gate) return _active.Count > 0; } }

    internal bool Contains(AutoModOperation operation)
    {
        lock (_gate) return _active.Contains(operation);
    }

    internal bool TryStart(AutoModOperation operation)
    {
        lock (_gate)
        {
            if (_active.Contains(operation) || operation == AutoModOperation.Loading &&
                _active.Any(value => value is AutoModOperation.Rule or AutoModOperation.Journal))
            {
                if (operation == AutoModOperation.Loading) _refreshPending = true;
                return false;
            }
            if (operation != AutoModOperation.Export && _active.Contains(AutoModOperation.Loading)) return false;
            return _active.Add(operation);
        }
    }

    internal bool Finish(AutoModOperation operation, bool disposed)
    {
        lock (_gate)
        {
            _active.Remove(operation);
            var refresh = !disposed && _refreshPending && !_active.Any(value =>
                value is AutoModOperation.Loading or AutoModOperation.Rule or AutoModOperation.Journal);
            if (refresh) _refreshPending = false;
            return refresh;
        }
    }
}
