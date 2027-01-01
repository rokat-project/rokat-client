using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Files;

/// <summary>Projects a folder or explicitly published file into one selectable explorer tile.</summary>
public sealed class CatalogTileItem
{
    public CatalogTileItem(FileFolderDto folder)
    {
        Folder = folder;
    }

    public CatalogTileItem(CatalogFileDto file)
    {
        File = file;
    }

    public FileFolderDto? Folder { get; }
    public CatalogFileDto? File { get; }
    public string Name => Folder?.Name ?? File?.DisplayName ?? string.Empty;
    public bool IsFolder => Folder is not null;
    public bool IsImage => File?.IsImage() == true;
    public bool IsVideo => File?.IsVideo() == true;
    public bool IsAudio => File?.IsAudio() == true;
    public bool HasContent => File?.HasContent() == true;
    public bool CanPreview => IsImage || IsVideo || IsAudio || HasContent;
    public bool IsFile => File is not null;
    public bool ShowPrimaryActionButton => IsFolder || IsVideo || IsAudio;
    public TextValue PrimaryAction => TextValue.Resource(IsFolder ? "UiOpen" :
        IsVideo || IsAudio ? "UiPlay" : CanPreview ? "UiPreview" : "UiDownload");
    public TextValue PrimaryActionHint => PrimaryAction;

    public FileAttachmentDto? Image =>
        File is not null && (IsImage || IsVideo) ? File.ToAttachmentReference() : null;

    public TextValue Details
    {
        get
        {
            if (Folder is not null) return TextValue.Resource("UiFolder");
            var size = AttachmentImageInfo.FormatSize(File?.Size ?? 0);
            if (!IsAudio) return size;
            var extension = Path.GetExtension(Name);
            return extension.Length is >= 2 and <= 6 && extension[1..].All(char.IsAsciiLetterOrDigit)
                ? $"{extension[1..].ToUpperInvariant()} · {size}" : size;
        }
    }
}
