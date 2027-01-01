using System.Collections.ObjectModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns the editable permission and channel selections for one bot installation.</summary>
internal sealed class BotAccessSelection
{
    public ObservableCollection<BotPermissionChoice> Permissions { get; } = [];
    public ObservableCollection<BotChannelChoice> Channels { get; } = [];

    public void Apply(BotManifestDto? manifest, BotInstallationDto? source,
        IReadOnlyList<ChannelSummary> channels, Action changed)
    {
        Clear();
        if (manifest is not null)
            foreach (var permission in manifest.RequiredPermissions.Concat(manifest.OptionalPermissions).Distinct())
            {
                var choice = new BotPermissionChoice(permission, manifest.RequiredPermissions.Contains(permission),
                    source?.Permissions.Contains(permission) == true);
                choice.PropertyChanged += (_, _) => changed();
                Permissions.Add(choice);
            }

        foreach (var channel in channels)
        {
            var choice = new BotChannelChoice(channel.Id,
                channel.Name + " · " + Strings.Get("ChannelAdminUxType" + channel.Type),
                source?.ChannelIds.Contains(channel.Id) == true);
            choice.PropertyChanged += (_, _) => changed();
            Channels.Add(choice);
        }
    }

    private void Clear()
    {
        Permissions.Clear();
        Channels.Clear();
    }

    // Required permissions are controlled by the manifest.
    public Dictionary<string, bool> Draft(BotInstallationDto source) =>
        Permissions.Where(p => !p.Required && p.Selected != source.Permissions.Contains(p.Permission))
            .ToDictionary(p => p.Permission, p => p.Selected);

    public void Restore(Dictionary<string, bool> draft)
    {
        foreach (var permission in Permissions)
            if (!permission.Required && draft.TryGetValue(permission.Permission, out var selected))
                permission.Selected = selected;
    }

    public string[] SelectedPermissions() => [.. Permissions.Where(p => p.Required || p.Selected)
        .Select(p => p.Permission)];

    public Guid[] SelectedChannels() => [.. Channels.Where(c => c.Selected).Select(c => c.Id)];
}
