using Avalonia.Controls;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.ViewModels.Profile;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Opens an image crop dialog owned by the host window and scoped to the caller's view lifetime.</summary>
internal static class AvatarCropExtensions
{
    internal static void AttachProfileCropEditors(this Control host)
    {
        ProfileEditorViewModel? current = null;
        CancellationTokenSource? lifetime = null;
        host.ObserveAttachedDataContext<ProfileEditorViewModel>(editor =>
        {
            if (ReferenceEquals(current, editor)) return;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            current?.SetAvatarCropEditor(null);
            current?.SetBannerCropEditor(null);
            current = editor;
            if (editor is null) return;

            lifetime = new CancellationTokenSource();
            var viewToken = lifetime.Token;
            editor.SetAvatarCropEditor((content, crop, token) =>
                host.EditImageCropAsync(content, crop, viewToken, token: token));
            editor.SetBannerCropEditor((content, crop, token) =>
                host.EditImageCropAsync(content, crop, viewToken, banner: true, token: token));
        });
    }

    internal static async Task<ProfileCropDto?> EditImageCropAsync(this Control host, ProfileAvatarContent content,
        ProfileCropDto crop, CancellationToken? viewLifetime, bool banner = false, bool square = false,
        string? titleKey = null, string? hintKey = null, Func<bool>? canOpen = null,
        CancellationToken token = default)
    {
        if (TopLevel.GetTopLevel(host) is not Window owner) return null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, viewLifetime ?? new CancellationToken(true));
        token = request.Token;
        try
        {
            using var preview = await AvatarImageProcessor.DecodeAsync(content.Bytes, token, banner || square);
            token.ThrowIfCancellationRequested();
            if (canOpen?.Invoke() == false) return null;
            var dialog = new AvatarCropWindow(content, preview, crop, banner, square, titleKey, hintKey);
            return await dialog.ShowEditorAsync(owner, token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return null;
        }
    }
}
