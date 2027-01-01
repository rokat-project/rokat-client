using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Presents channel settings and restrictions from the current server snapshot.</summary>
public sealed partial class ChannelSettingsViewModel : ObservableObject
{
    private ChannelPermission _effectivePermissions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextRestrictions), nameof(HasTextRestrictions), nameof(TextRestrictionDescription))]
    private partial ChannelSettingsDto? Settings { get; set; }

    public bool HasTextRestrictions => TextRestrictions.Count > 0;
    public TextValue TextRestrictionDescription =>
        TextValue.Join("\n", TextRestrictions.Select(item => item.Description));

    public IReadOnlyList<ChannelRestrictionItem> TextRestrictions
    {
        get
        {
            if (Settings is not { Type: ChannelType.Text } settings) return [];
            var restrictions = new List<ChannelRestrictionItem>();
            if (settings.IsArchived)
                restrictions.Add(new ChannelRestrictionItem(null,
                    TextValue.Resource("ArchivedReadOnly")));
            foreach (var (permission, key) in new[]
                     {
                         (ChannelPermission.AttachFiles, "ChannelSettingsNoUpload"),
                         (ChannelPermission.AddReactions, "ChannelSettingsNoReactions")
                     })
                if (!_effectivePermissions.HasFlag(ChannelPermission.ViewChannel | permission))
                    restrictions.Add(new ChannelRestrictionItem(permission, TextValue.Resource(key)));
            foreach (var (permission, deniedKey) in new[]
                     {
                         (ChannelPermission.CreatePolls, "ChannelPollsDenied"),
                         (ChannelPermission.SendVoiceMessages, "ChannelVoiceMessagesDenied")
                     })
            {
                var allowed = !settings.IsArchived &&
                              _effectivePermissions.HasFlag(ChannelPermission.ViewChannel | permission);
                if (!allowed) restrictions.Add(new ChannelRestrictionItem(permission, TextValue.Resource(deniedKey)));
            }

            if (settings.IsArchived || !_effectivePermissions.HasFlag(ChannelPermission.ManagePinnedMessages))
                restrictions.Add(new ChannelRestrictionItem(ChannelPermission.ManagePinnedMessages,
                    TextValue.Resource("ChannelPinnedMessagesDenied")));
            return restrictions;
        }
    }

    /// <summary>Replaces channel metadata and refreshes restrictions when effective permissions change.</summary>
    public void ApplySnapshot(ChannelSettingsDto? settings, ChannelPermission? effectivePermissions = null)
    {
        var changedPermissions = _effectivePermissions != (effectivePermissions ?? ChannelPermission.None);
        _effectivePermissions = effectivePermissions ?? ChannelPermission.None;
        Settings = settings;
        if (!changedPermissions) return;

        OnPropertyChanged(nameof(TextRestrictions));
        OnPropertyChanged(nameof(HasTextRestrictions));
        OnPropertyChanged(nameof(TextRestrictionDescription));
    }
}
