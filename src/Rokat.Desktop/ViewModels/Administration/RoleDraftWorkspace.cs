namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Retains independent role drafts while the administrator switches roles.</summary>
internal sealed class RoleDraftWorkspace
{
    private readonly Dictionary<Guid, RoleEditorDraft> _drafts = [];
    internal RoleEditorDraft? NewDraft { get; private set; }
    internal IEnumerable<KeyValuePair<Guid, RoleEditorDraft>> Drafts => _drafts.Select(pair => pair);

    internal RoleEditorDraft? Restore(Guid? id) =>
        id is { } key ? _drafts.GetValueOrDefault(key) : NewDraft;

    internal void Remember(Guid? roleId, RoleEditorDraft draft, bool changed)
    {
        if (roleId is not { } id)
        {
            NewDraft = changed ? draft : null;
            return;
        }
        if (changed) _drafts[id] = draft;
        else _drafts.Remove(id);
    }

    internal void Set(Guid id, RoleEditorDraft draft) => _drafts[id] = draft;
    internal void SetNew(RoleEditorDraft draft) => NewDraft = draft;
    internal void Remove(Guid id) => _drafts.Remove(id);

    internal void Clear()
    {
        _drafts.Clear();
        NewDraft = null;
    }

    internal void Accept(Guid? savedId, Guid resultId, RoleEditorDraft saved, bool editingSaved,
        RoleEditorDraft current)
    {
        var remaining = Restore(savedId);
        if (editingSaved) remaining = current == saved ? null : current;
        else if (remaining == saved) remaining = null;
        _drafts.Remove(resultId);
        if (savedId is null) NewDraft = null;
        if (remaining is not null) _drafts[resultId] = remaining;
    }
}
