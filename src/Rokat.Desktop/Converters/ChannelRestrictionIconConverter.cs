using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses the glyph for a text-channel restriction.</summary>
public static class ChannelRestrictionIconConverter
{
    public static FuncValueConverter<ChannelRestrictionItem, LucideIconKind> Instance { get; } =
        new(item => item?.RestrictedPermission switch
        {
            ChannelPermission.AttachFiles => LucideIconKind.FileUp,
            ChannelPermission.AddReactions => LucideIconKind.FaceSlightlySmiling,
            ChannelPermission.CreatePolls => LucideIconKind.List,
            ChannelPermission.SendVoiceMessages => LucideIconKind.Mic,
            ChannelPermission.ManagePinnedMessages => LucideIconKind.Pin,
            _ => LucideIconKind.Archive
        });
}
