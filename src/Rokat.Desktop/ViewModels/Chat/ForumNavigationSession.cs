using Avalonia.Threading;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Serializes forum actions and keeps topic reads tied to the visit that started them.</summary>
internal sealed class ForumNavigationSession(IForumApi api, ChatReadContext context, Func<Guid?> selection)
{
    private CancellationTokenSource? _postReload;
    private Guid? _scope;
    private long _settingsReload;

    public long Version { get; private set; }
    public long EditorVersion { get; private set; }
    private TaskCompletionSource? _activeAction;
    public bool IsBusy => _activeAction is not null;
    public event Action<bool>? BusyChanged;

    public bool RefreshSelection()
    {
        var current = selection();
        if (current == _scope) return false;
        _scope = current;
        Version++;
        InvalidateEditor();
        _postReload?.Cancel();
        return true;
    }

    public void InvalidateEditor() => EditorVersion++;

    public async Task RunActionAsync(Func<Task> action, Action<Exception> reportError)
    {
        if (IsBusy || context.Lifetime.IsCancellationRequested) return;
        var origin = selection();
        var version = Version;
        var active = _activeAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BusyChanged?.Invoke(true);
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (IsCurrent(origin, version)) reportError(error);
        }
        finally
        {
            _activeAction = null;
            active.SetResult();
            BusyChanged?.Invoke(false);
        }
    }

    public async Task RunNavigationAsync(Func<bool> isCurrent, Func<Task> action, Action<Exception> reportError)
    {
        // A later click can arrive while a superseded topic is still subscribing.
        while (_activeAction is { } active && isCurrent())
            await active.Task.WaitAsync(context.Lifetime);
        if (isCurrent()) await RunActionAsync(action, reportError);
    }

    public async Task OpenAsync(Guid postId, TextChannelCoordinator coordinator,
        Action<ForumPostDto, ForumSettingsDto> present, Func<bool>? canCommit = null)
    {
        var origin = selection();
        var version = Version;
        var post = await api.GetForumPostAsync(context.Address, context.AccessToken, postId, context.Lifetime);
        if (!IsCurrent(origin, version)) return;
        var settings = await api.GetForumAsync(context.Address, context.AccessToken, post.ForumId, context.Lifetime);
        if (!IsCurrent(origin, version)) return;
        if (canCommit?.Invoke() == false) return;
        await CommitAsync(post, coordinator, () => present(post, settings), canCommit);
    }

    public async Task CommitAsync(ForumPostDto post, TextChannelCoordinator coordinator, Action present,
        Func<bool>? isCurrent = null, CancellationToken cancellationToken = default)
    {
        var origin = selection();
        var version = Version;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime, context.Selection,
            cancellationToken);
        await coordinator.OpenForumPostAsync(post, DispatchCommit, pending.Token);
        return;

        Task DispatchCommit(Action commit, CancellationToken token)
        {
            // Check selection on the UI thread immediately before the irreversible handoff.
            // A cancelled dispatch leaves the coordinator free to restore the original subscription.
            return Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrent(origin, version) || isCurrent?.Invoke() == false)
                    throw new OperationCanceledException(token);
                commit();
                present();
            }, DispatcherPriority.Default, token).GetTask();
        }
    }

    public async Task<ForumSettingsDto?> ReloadSettingsAsync(Guid forumId)
    {
        var origin = selection();
        var version = Version;
        var request = ++_settingsReload;
        bool Current() => request == _settingsReload && IsCurrent(origin, version);
        try
        {
            var settings = await api.GetForumAsync(context.Address, context.AccessToken, forumId, context.Lifetime);
            return Current() ? settings : null;
        }
        catch (Exception) when (!Current()) { return null; }
    }

    public async Task<ForumPostDto?> ReloadPostAsync(Guid postId)
    {
        var version = Version;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime, context.Selection);
        var previous = _postReload;
        _postReload = request;
        bool Current() => !request.IsCancellationRequested && ReferenceEquals(request, _postReload) &&
            IsCurrent(postId, version);
        try
        {
            previous?.Cancel();
            var post = await api.GetForumPostAsync(context.Address, context.AccessToken, postId, request.Token);
            return Current() ? post : null;
        }
        catch (Exception) when (!Current()) { return null; }
        finally
        {
            if (ReferenceEquals(_postReload, request)) _postReload = null;
        }
    }

    private bool IsCurrent(Guid? origin, long version) =>
        !context.Lifetime.IsCancellationRequested && version == Version && origin == selection();
}
