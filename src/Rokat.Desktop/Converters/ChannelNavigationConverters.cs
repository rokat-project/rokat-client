using Avalonia;
using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.Controls.Administration;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses the channel tree indentation and glyph from an item's semantic data.</summary>
public static class ChannelNavigationConverters
{
    public static FuncValueConverter<ChatChannelItem, Thickness> Indent { get; } =
        new(item => new Thickness((item?.Depth ?? 0) * 12, 0, 0, 0));

    public static FuncValueConverter<ChatChannelItem, LucideIconKind> Icon { get; } =
        new(item => item is null ? LucideIconKind.Hash :
            TryGetIconKind(item.Summary.IconKey, out var kind) ? kind :
            item.Summary.IsAnnouncement ? LucideIconKind.Megaphone :
            item.Summary.Type == ChannelType.Forum ? LucideIconKind.MessagesSquare : LucideIconKind.Hash);

    public static FuncValueConverter<ChatChannelItem, LucideIconKind> ForumIcon { get; } =
        new(item => item is not null && TryGetIconKind(item.Summary.IconKey, out var kind)
            ? kind
            : LucideIconKind.MessageSquare);

    internal static bool TryGetIconKind(string? key, out LucideIconKind kind) =>
        ChannelIconCatalog.TryGetKind(key, out kind);
}
