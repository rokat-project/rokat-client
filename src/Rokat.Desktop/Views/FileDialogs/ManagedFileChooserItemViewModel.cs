using Lucide.Avalonia;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Snapshot shared by the list, virtualized cards and shortcuts. Rendering never reads the disk.</summary>
internal sealed record ManagedFileChooserItemViewModel(string Path, string Name, bool IsDirectory,
    long Size, DateTime Modified, LucideIconKind? SpecialIcon = null)
{
    public string? ImagePath => !IsDirectory && FileDialogImage.IsSupported(Name) ? Path : null;
    public string Type => IsDirectory ? Strings.Get("UiFolder") : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
    public string SizeText => IsDirectory ? string.Empty : AttachmentImageInfo.FormatSize(Size);
    public string DateText => Modified.ToString("g", Strings.Culture);
    public string Details => IsDirectory ? Type : SizeText;

    public LucideIconKind Icon => SpecialIcon ?? (IsDirectory ? LucideIconKind.Folder : ImagePath is not null
        ? LucideIconKind.Image : FileContentKinds.IsArchive(Name) ? LucideIconKind.FileArchive : LucideIconKind.File);
}
