using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Retains per-role permission drafts against the last channel overwrite snapshot.</summary>
internal sealed class ChannelPermissionWorkspace
{
    private readonly Dictionary<Guid, ChannelRoleOverwriteDto> _drafts = [];
    public int DraftCount => _drafts.Count;
    public IReadOnlyList<ChannelRoleOverwriteDto> Overwrites { get; set; } = [];
    public bool IsApplying { get; private set; }

    private ChannelRoleOverwriteDto? Saved(Guid role, Guid? channel) =>
        Overwrites.FirstOrDefault(item => item.ChannelId == channel && item.RoleId == role);

    public bool CanClear(Guid role, Guid? channel) => _drafts.TryGetValue(role, out var draft)
        ? draft.Allow != ChannelPermission.None || draft.Deny != ChannelPermission.None
        : Saved(role, channel) is not null;

    public void ClearDrafts() => _drafts.Clear();

    public bool DropUnavailableRoles(IReadOnlyList<RoleDto> roles)
    {
        var unavailable = _drafts.Keys.Except(roles.Select(role => role.Id)).ToArray();
        foreach (var id in unavailable) _drafts.Remove(id);
        return unavailable.Length > 0;
    }

    public void Apply(Guid? role, Guid? channel, IEnumerable<ChannelPermissionRule> rules)
    {
        IsApplying = true;
        try
        {
            var current = role is { } id ? _drafts.GetValueOrDefault(id) ?? Saved(id, channel) : null;
            foreach (var rule in rules)
                rule.Mode = ChannelPermissionDraft.Mode(current, rule.Permission);
        }
        finally { IsApplying = false; }
    }

    /// <summary>Freezes all edited roles in stable order so a retried create can reuse its request ID.</summary>
    public IReadOnlyList<InitialChannelOverwriteDto>? InitialRules() => _drafts.Count == 0 ? null :
        _drafts.Values.OrderBy(rule => rule.RoleId)
            .Select(rule => new InitialChannelOverwriteDto(rule.RoleId, rule.Allow, rule.Deny)).ToArray();

    public IReadOnlyList<ChannelOverwriteUpdateDto>? Changes() => _drafts.Count == 0 ? null :
        _drafts.Values.OrderBy(rule => rule.RoleId)
            .Select(rule => new ChannelOverwriteUpdateDto(rule.RoleId, rule.Allow, rule.Deny, rule.Version)).ToArray();

    /// <summary>Accepts only the submitted roles, leaving unrelated and inherited permissions alone.</summary>
    public void AcceptUpdate(Guid channelId, IReadOnlyList<ChannelRoleOverwriteDto>? saved)
    {
        if (_drafts.Count == 0) return;
        if (saved is null || saved.Count != _drafts.Values.Count(rule =>
                rule.Allow != ChannelPermission.None || rule.Deny != ChannelPermission.None) ||
            saved.Select(rule => rule.RoleId).Distinct().Count() != saved.Count ||
            saved.Any(rule => rule.ChannelId != channelId || !_drafts.TryGetValue(rule.RoleId, out var draft) ||
                rule.Allow != draft.Allow || rule.Deny != draft.Deny || rule.Version <= draft.Version))
            throw new InvalidOperationException("The server did not confirm the submitted channel permissions.");

        Overwrites = [.. Overwrites.Where(rule => rule.ChannelId != channelId || !_drafts.ContainsKey(rule.RoleId)), .. saved];
        _drafts.Clear();
    }

    /// <summary>Reapplies edited permission bits over the latest server revision without reverting other changes.</summary>
    public void Rebase(Guid channelId, IReadOnlyList<ChannelRoleOverwriteDto> latest)
    {
        foreach (var (role, draft) in _drafts.ToArray())
        {
            var previous = Saved(role, channelId);
            var current = latest.FirstOrDefault(item => item.ChannelId == channelId && item.RoleId == role);
            var allow = current?.Allow ?? ChannelPermission.None;
            var deny = current?.Deny ?? ChannelPermission.None;
            var removeEmpty = current is not null &&
                (draft.Allow | draft.Deny | allow | deny) == ChannelPermission.None;
            var edited = ((previous?.Allow ?? ChannelPermission.None) ^ draft.Allow) |
                         ((previous?.Deny ?? ChannelPermission.None) ^ draft.Deny);
            var nextAllow = (allow & ~edited) | (draft.Allow & edited);
            var nextDeny = (deny & ~edited) | (draft.Deny & edited);
            if (allow == nextAllow && deny == nextDeny && !removeEmpty)
                _drafts.Remove(role);
            else
                _drafts[role] = new ChannelRoleOverwriteDto(channelId, role, nextAllow, nextDeny, current?.Version ?? 0);
        }
        Overwrites = latest;
    }

    public void AcceptCreation(Guid channelId, IReadOnlyList<InitialChannelOverwriteDto>? rules)
    {
        Overwrites = rules?.Select(rule =>
            new ChannelRoleOverwriteDto(channelId, rule.RoleId, rule.Allow, rule.Deny, 1)).ToArray() ?? [];
        _drafts.Clear();
    }

    public void InheritAll(Guid role, Guid? channel)
    {
        if (Saved(role, channel) is { } saved)
            _drafts[role] = saved with { Allow = ChannelPermission.None, Deny = ChannelPermission.None };
        else
            _drafts.Remove(role);
    }

    public void Record(Guid role, Guid? channel, IEnumerable<ChannelPermissionRule> rules)
    {
        var saved = Saved(role, channel);
        var (allow, deny) = ChannelPermissionDraft.BuildMasks(rules, _drafts.GetValueOrDefault(role) ?? saved);
        if (allow == (saved?.Allow ?? ChannelPermission.None) && deny == (saved?.Deny ?? ChannelPermission.None))
            _drafts.Remove(role);
        else
            _drafts[role] = new ChannelRoleOverwriteDto(channel ?? Guid.Empty, role, allow, deny, saved?.Version ?? 0);
    }
}
