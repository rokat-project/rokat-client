using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns staged files and temporary screenshots retained by outgoing transfers.</summary>
internal sealed class DirectFileDraftStore(Action<IReadOnlyList<DirectFileDraft>> changed)
{
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<DirectConversationKey, List<DirectFileDraft>> _drafts = [];
    private DirectConversationKey? _selected;
    private readonly Dictionary<DirectConversationKey, List<DirectFileDraft>> _offered = [];

    public void Select(DirectConversationKey? key)
    {
        _selected = key;
        Publish();
    }

    public IReadOnlyList<DirectFileDraft> Capture(DirectConversationKey key) => _drafts[key];

    public bool IsCurrent(DirectConversationKey key, IReadOnlyList<DirectFileDraft> state) =>
        _drafts.TryGetValue(key, out var drafts) && ReferenceEquals(drafts, state);

    private void Publish() =>
        changed(_selected is { } key && _drafts.TryGetValue(key, out var drafts) ? [.. drafts] : []);

    public IReadOnlyList<DirectFileDraft> Stage(ChatClipboardContent content)
    {
        if (_selected is not { } key || content.Paths.Count == 0)
        {
            content.Image?.Dispose();
            return [];
        }
        if (!_drafts.TryGetValue(key, out var drafts)) _drafts[key] = drafts = [];
        var paths = drafts.Select(file => file.SourcePath).ToHashSet(PathComparer);
        var added = content.Paths.Where(paths.Add).Select(path => new DirectFileDraft(path, content.Image)).ToArray();
        if (added.Length == 0) content.Image?.Dispose();
        else
        {
            drafts.AddRange(added);
            Publish();
        }
        return added;
    }

    public void Remove(DirectFileDraft file)
    {
        Take(file);
        file.Image?.Dispose();
    }

    // The caller owns the removed file until it is restored or handed to a transfer.
    public void Take(DirectFileDraft file)
    {
        if (_selected is { } key && _drafts.TryGetValue(key, out var drafts) && drafts.Remove(file)) Publish();
    }

    public void TakeAll(DirectConversationKey key)
    {
        _drafts[key].Clear();
        if (_selected == key) Publish();
    }

    public bool Restore(DirectConversationKey key, IReadOnlyList<DirectFileDraft> state,
        IReadOnlyList<DirectFileDraft> files)
    {
        if (!IsCurrent(key, state)) return false;
        var drafts = _drafts[key];
        var current = drafts.Select(file => file.SourcePath).ToHashSet(PathComparer);
        var returning = new List<DirectFileDraft>(files.Count);
        foreach (var file in files)
        {
            if (current.Add(file.SourcePath)) returning.Add(file);
            else file.Image?.Dispose();
        }
        if (returning.Count > 0)
        {
            drafts.InsertRange(0, returning);
            if (_selected == key) Publish();
        }
        return true;
    }

    public void RemoveConversation(DirectConversationKey key)
    {
        if (_drafts.Remove(key, out var drafts))
            foreach (var file in drafts) file.Image?.Dispose();
        ReleaseOffer(key);
        if (_selected == key) Publish();
    }

    public void KeepOffer(DirectConversationKey key, IReadOnlyList<DirectFileDraft> files)
    {
        ReleaseOffer(key);
        _offered[key] = [.. files];
    }

    private void ReleaseOffer(DirectConversationKey key)
    {
        if (_offered.Remove(key, out var files))
            foreach (var file in files) file.Image?.Dispose();
    }

    public void UpdateOffer(DirectConversationKey key, DirectFileOverview? transfer)
    {
        // An inbox has one live transfer or retry, even when the next offer belongs to another peer.
        foreach (var (owner, files) in _offered.ToArray())
        {
            if (owner.InstanceId != key.InstanceId || owner.ProfileId != key.ProfileId) continue;
            if (key != owner && transfer is null) continue;
            if (key != owner || transfer is null || transfer.Incoming)
            {
                ReleaseOffer(owner);
                continue;
            }

            if (transfer.State == DirectFileState.Declined && _drafts.TryGetValue(owner, out var drafts))
            {
                var paths = transfer.Files.Select(item => item.SourcePath)
                    .ToHashSet(PathComparer);
                var returning = files.FindAll(file => paths.Contains(file.SourcePath));
                files.RemoveAll(file => paths.Contains(file.SourcePath));
                Restore(owner, drafts, returning);
            }

            var retained = transfer.Files.Where(item => item.State != DirectFileState.Declined &&
                !(item.State == DirectFileState.Cancelled && item.SkipRequested))
                .Select(item => item.SourcePath).ToHashSet(PathComparer);
            for (var index = files.Count - 1; index >= 0; index--)
            {
                var file = files[index];
                if (PathComparer.Equals(file.SourcePath, transfer.SourcePath) || retained.Contains(file.SourcePath)) continue;
                files.RemoveAt(index);
                file.Image?.Dispose();
            }
            if (files.Count == 0) _offered.Remove(owner);
        }
    }

    public void ClearDrafts()
    {
        foreach (var drafts in _drafts.Values)
            foreach (var file in drafts) file.Image?.Dispose();
        _drafts.Clear();
        _selected = null;
        Publish();
    }

    public void ClearOffers()
    {
        foreach (var key in _offered.Keys.ToArray()) ReleaseOffer(key);
    }
}
