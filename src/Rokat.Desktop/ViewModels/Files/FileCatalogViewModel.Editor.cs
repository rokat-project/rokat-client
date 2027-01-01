using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Applies editor operations to the current server and current versions of catalog entries.</summary>
public sealed partial class FileCatalogViewModel
{
    internal event Action<FileCatalogViewModel, CatalogEditorViewModel>? EditorRequested;

    [RelayCommand(CanExecute = nameof(CanRequestCreateFolder))]
    private void CreateFolder()
    {
        RequestEditor(CatalogAction.CreateFolder);
    }

    private bool CanRequestCreateFolder() => CanRequestEditor(CatalogAction.CreateFolder);

    internal void RequestEditor(CatalogAction action)
    {
        if (action == CatalogAction.Delete && SelectedItem?.Folder is { } folder && !_tree.HasChildren(folder.FolderId))
        {
            _ = CheckFolderDeleteAsync(folder.FolderId);
            return;
        }
        if (EditorRequested is { } present && CreateEditor(action) is { } editor) present(this, editor);
    }

    private async Task CheckFolderDeleteAsync(Guid folderId)
    {
        var parent = CurrentFolderId;
        bool? blocked = null;
        await RunAsync(async () =>
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _catalogAccess.Token);
            try
            {
                var page = await _api.GetCatalogAsync(Address, Token, folderId, cancellationToken: request.Token);
                if (!request.IsCancellationRequested)
                    blocked = page.Folders.Count > 0 || page.Files.Count > 0 || page.HasMore;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        });
        if (blocked is null || !IsOpen || CurrentFolderId != parent || SelectedItem?.Folder?.FolderId != folderId)
            return;
        if (EditorRequested is { } present && CreateEditor(CatalogAction.Delete, blocked.Value) is { } editor)
            present(this, editor);
    }

    private bool CanRequestEditor(CatalogAction action)
    {
        return !Busy && IsOpen && CanCreateFolder &&
               (action == CatalogAction.CreateFolder || SelectedItem is { } item && Items.Contains(item));
    }

    internal CatalogEditorViewModel? CreateEditor(CatalogAction action, bool contentsPresent = false)
    {
        var selected = SelectedItem;
        if (!CanRequestEditor(action)) return null;
        var fileId = selected?.File?.CatalogFileId;
        var folderId = selected?.Folder?.FolderId;
        var parentId = CurrentFolderId;
        var name = selected?.Name ?? string.Empty;
        var destination = Destinations.FirstOrDefault(item =>
            item.Id == (selected?.File?.FolderId ?? selected?.Folder?.ParentFolderId));
        var destinations = Destinations.Select(item => item with
        {
            IsUnavailable = action == CatalogAction.Move && folderId is { } source &&
                            item.Id is { } target && _tree.IsWithin(target, source)
        }).ToArray();
        var deleteBlocked = contentsPresent || folderId is { } folder && _tree.HasChildren(folder);
        var description = action switch
        {
            CatalogAction.CreateFolder => LocationText,
            CatalogAction.Delete when deleteBlocked => name,
            CatalogAction.Delete => TextValue.Raw("«{0}»\n{1}", name,
                TextValue.Resource(selected?.IsFolder == true
                    ? "UiOnlyEmptyFoldersCanBeDeleted"
                    : "UiTheCatalogEntryWillBeRemovedMessageAttachmentsStay")),
            _ => name
        };
        return new CatalogEditorViewModel(action, action == CatalogAction.CreateFolder ? string.Empty : name,
            action == CatalogAction.CreateFolder || folderId.HasValue, destination,
            destinations,
            description, (operation, draft, target, token) =>
                SubmitEditAsync(operation, draft, target, parentId, fileId, folderId, token), deleteBlocked);
    }

    private async Task<TextValue> SubmitEditAsync(CatalogAction action, string name, CatalogDestination? destination,
        Guid? parentId, Guid? fileId, Guid? folderId, CancellationToken cancellationToken)
    {
        if (Busy || !IsOpen || !CanCreateFolder || CurrentFolderId != parentId ||
            (action == CatalogAction.Move &&
                (destination is null || Destinations.All(item => item.Id != destination.Id) ||
                 folderId is { } source && destination.Id is { } target && _tree.IsWithin(target, source))))
            return TextValue.Resource("UiTheItemChangedRefreshBeforeRetrying");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = request.Token;
        var accessRevision = AccessRevision;
        var saved = false;
        Busy = true;
        try
        {
            if (action == CatalogAction.CreateFolder)
            {
                await _api.CreateFolderAsync(Address, Token,
                    new CreateFileFolderRequest(Guid.NewGuid(), name, parentId), token);
            }
            else if (Files.FirstOrDefault(item => item.CatalogFileId == fileId) is { } file)
            {
                if (action == CatalogAction.Delete)
                    await _api.DeleteCatalogFileAsync(Address, Token, file.CatalogFileId, token);
                else
                    await _api.UpdateCatalogFileAsync(Address, Token, file.CatalogFileId,
                        new UpdateCatalogFileRequest(Guid.NewGuid(), action == CatalogAction.Move ? file.DisplayName : name,
                            action == CatalogAction.Move ? destination?.Id : file.FolderId,
                            file.Version), token);
            }
            else if (Folders.FirstOrDefault(item => item.FolderId == folderId) is { } folder)
            {
                if (action == CatalogAction.Delete)
                    await _api.DeleteFolderAsync(Address, Token, folder.FolderId, folder.Version, token);
                else
                    await _api.UpdateFolderAsync(Address, Token, folder.FolderId,
                        new UpdateFileFolderRequest(Guid.NewGuid(), action == CatalogAction.Move ? folder.Name : name,
                            action == CatalogAction.Move ? destination?.Id : folder.ParentFolderId, folder.Version),
                        token);
            }
            else
            {
                return TextValue.Resource("UiTheItemChangedRefreshBeforeRetrying");
            }

            saved = true;
            return string.Empty;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return string.Empty;
        }
        catch (AppApiException exception) when (action == CatalogAction.CreateFolder &&
                                                exception.ServerCode == ApiErrorCodes.Conflict)
        {
            return TextValue.Resource("UiFolderNameAlreadyExists");
        }
        catch (Exception exception)
        {
            return DescribeError(exception);
        }
        finally
        {
            Busy = false;
            // A reopened catalog needs a fresh listing even if the previous edit failed.
            // Report read errors separately so a committed edit is not offered for resubmission.
            if (IsOpen && CanRead && (accessRevision != AccessRevision || saved && !token.IsCancellationRequested))
                await RunAsync(() => RefreshAsync(CatalogRead.Edit));
        }
    }
}
