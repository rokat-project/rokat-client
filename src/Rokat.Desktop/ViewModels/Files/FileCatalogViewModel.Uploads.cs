using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Coordinates upload selection and pins each upload to the folder where it was requested.</summary>
public sealed partial class FileCatalogViewModel
{
    private Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task>? _uploadFilePicker;
    private bool CanAcceptCatalogUploads => !_lifetime.IsCancellationRequested && CanUpload;

    internal void SetUploadFilePicker(
        Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task> picker)
    {
        _uploadFilePicker = picker;
    }

    internal void ClearUploadFilePicker(Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task> picker)
    {
        if (ReferenceEquals(_uploadFilePicker, picker)) _uploadFilePicker = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ChooseFilesToUploadAsync()
    {
        if (!CanAcceptCatalogUploads || _uploadFilePicker is not { } picker) return;
        var folderId = CurrentFolderId;
        var batchStarted = false;
        try
        {
            await picker(_lifetime.Token, async paths =>
            {
                if (!CanAcceptCatalogUploads || (!batchStarted && !ReferenceEquals(_uploadFilePicker, picker))) return;
                batchStarted = true;
                await Uploads.UploadFilesAsync(paths, folderId);
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (CanAcceptCatalogUploads && (batchStarted || ReferenceEquals(_uploadFilePicker, picker))) ShowError(exception);
        }
    }

    internal async Task UploadDroppedFilesAsync(Func<IReadOnlyList<string?>> readPaths)
    {
        if (!CanAcceptCatalogUploads) return;
        var folderId = CurrentFolderId;
        try
        {
            await Uploads.UploadFilesAsync(readPaths(), folderId);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_lifetime.IsCancellationRequested) ShowError(exception);
        }
    }
}
