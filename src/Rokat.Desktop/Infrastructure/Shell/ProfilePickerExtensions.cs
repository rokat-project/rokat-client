using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Selects profile archives and images.</summary>
internal static class ProfilePickerExtensions
{
    private const string ArchiveExtension = "rokat-profile";

    extension(TopLevel host)
    {
        internal async Task<string?> PickProfileArchiveToOpenAsync(CancellationToken token)
        {
            var file = await host.OpenSingleFileAsync(Strings.Get("OnboardingChooseArchive"), token,
                [CreateArchiveFileType()]);
            return file?.Path;
        }

        internal async Task<PickedLocalFile?> PickProfileArchiveToSaveAsync(CancellationToken token)
        {
            var file = await host.SaveFilePickerFromLocalFolderAsync(new FilePickerSaveOptions
            {
                Title = Strings.Get("ExportProfile"),
                SuggestedFileName = $"Rokat-profile-{DateTime.Now:yyyy-MM-dd-HHmmss}.{ArchiveExtension}",
                DefaultExtension = ArchiveExtension,
                FileTypeChoices = [CreateArchiveFileType()],
                ShowOverwritePrompt = true
            }, token);
            token.ThrowIfCancellationRequested();
            return file;
        }

        internal async Task<ProfileAvatarContent?> PickProfileImageAsync(bool banner,
            CancellationToken token)
        {
            var title = Strings.Get(banner ? "UiChooseBanner" : "ChooseAvatar");
            var file = await host.OpenSingleFileAsync(title, token,
            [
                new FilePickerFileType("PNG / JPEG / WebP / GIF")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"],
                    MimeTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"]
                }
            ]);
            if (file is null) return null;
            await using var stream = await file.OpenReadAsync();
            try
            {
                return await AvatarImageProcessor.CreateUploadAsync(stream, banner, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new InvalidDataException("Invalid avatar image.", exception);
            }
        }
    }

    private static FilePickerFileType CreateArchiveFileType() =>
        new(Strings.Get("ProfileArchiveFileType")) { Patterns = ["*." + ArchiveExtension] };
}
