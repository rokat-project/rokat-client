using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coordinates file picking with direct message file transfers.</summary>
public sealed partial class DirectMessagesViewModel
{
    private readonly DirectFilePickerSession _filePicker = new();

    internal void AttachFilePicker(object owner, Func<CancellationToken, Task<string[]>> pickOfferPathsAsync,
        Func<CancellationToken, Task<string?>> pickSaveDirectoryAsync,
        CancellationToken lifetime) =>
        _filePicker.Attach(owner, pickOfferPathsAsync, pickSaveDirectoryAsync, lifetime);

    internal void DetachFilePicker(object owner) => _filePicker.Detach(owner);
    private void ClearFilePicker() => _filePicker.Clear();

    [RelayCommand]
    private Task OfferFileFromPickerAsync() => _filePicker.Offer is { } pickPathsAsync
        ? StageFromPickerAsync(pickPathsAsync, _filePicker.Lifetime)
        : Task.CompletedTask;

    [RelayCommand]
    private Task AcceptFileFromPickerAsync() => _filePicker.Save is { } pickDirectoryAsync
        ? AcceptFileAsync(pickDirectoryAsync, _filePicker.Lifetime)
        : Task.CompletedTask;

    private async Task StageFromPickerAsync(Func<CancellationToken, Task<string[]>> pickPathsAsync, CancellationToken pickerLifetime)
    {
        if (!_visible || Selected is not { } selection) return;
        var version = ConversationVersion;

        try
        {
            var paths = await pickPathsAsync(pickerLifetime);
            if (paths.Length > 0 && IsCurrent()) StageFiles(new ChatClipboardContent(paths));
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (IsCurrent()) ReportFilePickerError();
        }

        return;

        bool IsCurrent() => IsCurrentFilePickerRequest(version, pickerLifetime) && Selected?.Key == selection.Key;
    }

    private async Task AcceptFileAsync(Func<CancellationToken, Task<string?>> pickDirectoryAsync,
        CancellationToken pickerLifetime)
    {
        if (!_visible || Selected is not { } selection || ActiveTransfer is not { } transfer || !CanAcceptFiles) return;
        var version = ConversationVersion;
        var indices = SelectedFileIndices();

        try
        {
            var directory = await pickDirectoryAsync(pickerLifetime);
            if (directory is null || !IsCurrent() || !CanAcceptFiles || !indices.SequenceEqual(SelectedFileIndices())) return;
            await RunAsync(() => _service.AcceptFilesAsync(selection.Key, transfer.Id, directory, indices, _lifetime));
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (IsCurrent()) ReportFilePickerError();
        }

        return;

        bool IsCurrent() => IsCurrentFilePickerRequest(version, pickerLifetime) && Selected?.Key == selection.Key &&
                            ActiveTransfer?.Id == transfer.Id;
    }

    private bool IsCurrentFilePickerRequest(long version, CancellationToken lifetime) =>
        _visible && !_lifetime.IsCancellationRequested && !lifetime.IsCancellationRequested &&
        lifetime == _filePicker.Lifetime && version == ConversationVersion;

    internal void ReportFilePickerError() => Error = Strings.Get("UiFilePickerFailed");
}
