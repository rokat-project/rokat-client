using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Exposes one pending upload and the server-side cancellation action.</summary>
public sealed partial class AdministrationUploadItem(FileUploadStatusDto upload, Func<Task> cancel) : ObservableObject
{
    public string ShortId => upload.UploadId.ToString("N")[..8];
    public TextValue State => TextValue.Resource("AdminUploadState" + upload.State).Or("AdminUploadStatePending");

    public TextValue Progress => upload.Offset is { } offset
        ? TextValue.Raw("{0} / {1}", ViewModels.Administration.AdministrationViewModel.FormatBytes(offset),
            ViewModels.Administration.AdministrationViewModel.FormatBytes(upload.ExpectedLength))
        : ViewModels.Administration.AdministrationViewModel.FormatBytes(upload.ExpectedLength);

    public TextValue ExpiresAt =>
        TextValue.Resource("AdminUploadExpires", TextValue.Raw("{0:g}", upload.ExpiresAt.ToLocalTime()));

    [ObservableProperty] public partial bool IsCancelConfirmationVisible { get; private set; }

    [RelayCommand]
    private void RequestCancel()
    {
        IsCancelConfirmationVisible = true;
    }

    [RelayCommand]
    private void KeepUpload()
    {
        IsCancelConfirmationVisible = false;
    }

    [RelayCommand]
    private async Task ConfirmCancelAsync()
    {
        await cancel();
        IsCancelConfirmationVisible = false;
    }
}
