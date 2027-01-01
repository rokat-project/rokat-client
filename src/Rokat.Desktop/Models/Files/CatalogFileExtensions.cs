namespace Rokat.Desktop.Models.Files;

/// <summary>Projects published catalog files into the image, playback and attachment contracts used by the desktop.</summary>
public static class CatalogFileExtensions
{
    extension(CatalogFileDto file)
    {
        public FileAttachmentDto ToAttachmentReference() =>
            new(file.FileId, file.DisplayName, file.Size, file.ContentType, file.CatalogFileId,
                PreviewWidth: file.PreviewWidth, PreviewHeight: file.PreviewHeight, IsAnimated: file.IsAnimated);

        public bool IsVideo() =>
            FileContentKinds.IsVideo(file.DisplayName, file.ContentType);

        public bool IsAudio() =>
            FileContentKinds.IsAudio(file.DisplayName, file.ContentType);

        public bool HasContent() =>
            FileContentKinds.HasContent(file.DisplayName);

        public bool IsImage() =>
            !file.IsVideo() && AttachmentImageInfo.IsImage(file.DisplayName, file.ContentType);
    }
}
