using Avalonia.Data.Converters;
using Lucide.Avalonia;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.Converters;

/// <summary>Chooses the file tile glyph from the catalog file's content type.</summary>
public static class CatalogTileIconConverter
{
    public static FuncValueConverter<CatalogTileItem, LucideIconKind> Instance { get; } =
        new(GetIcon);

    internal static LucideIconKind GetIcon(CatalogTileItem? item)
    {
        if (item is null) return LucideIconKind.File;
        if (item.IsFolder) return LucideIconKind.Folder;
        if (item.IsImage) return LucideIconKind.Image;
        if (item.IsVideo) return LucideIconKind.Play;
        if (item.IsAudio) return LucideIconKind.FileMusic;
        if (item.File is { } archive && FileContentKinds.IsArchive(archive.DisplayName))
            return LucideIconKind.FileArchive;
        return item.HasContent ? LucideIconKind.FileText : LucideIconKind.File;
    }
}
