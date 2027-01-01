namespace Rokat.Client.Core.Administration;

/// <summary>Replaces only edited permission choices while retaining bits outside the current channel editor.</summary>
public readonly record struct PermissionOverwriteDraft(ChannelPermission Allow, ChannelPermission Deny)
{
    public PermissionOverwriteDraft Choose(ChannelPermission permission, bool allow, bool deny)
    {
        if (allow && deny) throw new ArgumentException("One permission cannot be both allowed and denied.");
        return new PermissionOverwriteDraft((Allow & ~permission) | (allow ? permission : ChannelPermission.None),
            (Deny & ~permission) | (deny ? permission : ChannelPermission.None));
    }
}
