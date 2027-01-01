namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Reorders editable roles while retaining the positions of protected roles.</summary>
internal static class RoleOrderEditor
{
    internal static RoleDto[]? Move(IReadOnlyList<RoleDto> roles, Guid roleId, int destination,
        Func<RoleDto, bool> canEdit)
    {
        var movable = roles.Where(canEdit).ToList();
        var index = movable.FindIndex(role => role.Id == roleId);
        if (index < 0 || destination < 0 || destination >= movable.Count || index == destination) return null;
        var moved = movable[index];
        movable.RemoveAt(index);
        movable.Insert(destination, moved);
        var reordered = new Queue<RoleDto>(movable);
        return [.. roles.Select(role => canEdit(role) ? reordered.Dequeue() : role)];
    }
}
