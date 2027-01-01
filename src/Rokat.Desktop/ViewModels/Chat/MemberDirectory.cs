using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Projects the latest server member directory for participant cards and mention completion.</summary>
public sealed class MemberDirectory : ObservableObject
{
    private List<object> _rows = [];
    private Dictionary<Guid, string> _displayNames = [];
    private ProfileSession? _profile;
    public ObservableCollection<MemberGroupItem> Groups { get; } = [];
    public IReadOnlyList<object> Rows => _rows;

    internal IReadOnlyDictionary<Guid, string> DisplayNames => _displayNames;

    internal AvatarImageItem? GetAvatar(Guid userId) =>
        _displayNames.ContainsKey(userId) ? _profile?.GetAvatar(userId) : null;

    public void Clear()
    {
        if (Groups.Count == 0 && _rows.Count == 0) return;
        Groups.Clear();
        _profile = null;
        _rows = [];
        _displayNames = [];
        OnPropertyChanged(nameof(Rows));
    }

    public void Apply(MemberDirectoryResponse snapshot, ProfileSession? profile)
    {
        profile?.ReplaceScope("members", snapshot.Groups.SelectMany(group => group.Members).Select(member =>
            new AvatarReference(member.UserId, member.AvatarVersion, !string.IsNullOrWhiteSpace(member.AvatarUrl),
                member.AvatarCrop, member.ProfileVersion, IncludesCrop: true, AccentColor: member.AccentColor, IncludesAccentColor: true)));
        profile?.ApplyRoleColors(snapshot.Groups.SelectMany(group => group.Members));
        var unchanged = ReferenceEquals(_profile, profile) && Groups.Count == snapshot.Groups.Count;
        for (var index = 0; unchanged && index < Groups.Count; index++)
            unchanged = Groups[index].Matches(snapshot.Groups[index]);
        if (unchanged) return;
        var previous = new Dictionary<(Guid? RoleId, bool Offline), MemberGroupItem>();
        if (ReferenceEquals(_profile, profile))
            foreach (var group in Groups)
                previous.TryAdd(group.Key, group);
        Groups.Clear();
        var rows = new List<object>(snapshot.Groups.Sum(group => group.Members.Count + 1));
        var displayNames = new Dictionary<Guid, string>();
        foreach (var source in snapshot.Groups)
        {
            previous.Remove(MemberGroupItem.GetKey(source), out var prior);
            var group = prior?.Matches(source) == true ? prior : new MemberGroupItem(source, profile, prior);
            Groups.Add(group);
            rows.Add(group);
            rows.AddRange(group.Members);
            foreach (var member in group.Members) displayNames.TryAdd(member.UserId, member.DisplayName);
        }

        _rows = rows;
        _displayNames = displayNames;
        _profile = profile;
        OnPropertyChanged(nameof(Rows));
    }
}
