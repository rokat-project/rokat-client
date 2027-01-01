using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Confirms catalog deletion while keeping the ordinary catalog and image renderer reusable in chat.</summary>
public sealed partial class ServerEmojiCatalogViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PendingDeletionName), nameof(HasPendingDeletion))]
    private partial ServerEmojiDto? PendingDeletion { get; set; }

    public string PendingDeletionName => PendingDeletion?.Name ?? string.Empty;
    public bool HasPendingDeletion => PendingDeletion is not null;
    public bool HasAvailable => Available.Any();
    public bool CanEditCatalog => CanManage && !Busy && !IsRefreshing;

    [RelayCommand]
    private async Task ChooseImageAsync(Func<CancellationToken, Func<string, Task>, Task>? picker)
    {
        if (!CanEditCatalog || picker is null) return;
        var token = _lifetime.Token;
        var generation = _selectionGeneration;
        try
        {
            await picker(token, path => CanEditCatalog && generation == _selectionGeneration && !token.IsCancellationRequested
                ? SelectFileAsync(path)
                : Task.CompletedTask);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (CanManage && !token.IsCancellationRequested) ShowLocalFailure();
        }
    }

    [RelayCommand]
    private void PrepareDelete(ServerEmojiDto? emoji)
    {
        if (CanEditCatalog && emoji?.DeletedAt is null)
        {
            ClearRename();
            PendingDeletion = emoji;
        }
    }

    [RelayCommand]
    private void CancelDelete()
    {
        PendingDeletion = null;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        if (PendingDeletion is not { } selected || !CanEditCatalog) return;
        await DeleteAsync(selected);
        if (Available.All(value => value.Id != selected.Id)) PendingDeletion = null;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Name) && StatusIsError)
        {
            Status = string.Empty;
            StatusIsError = false;
        }

        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Busy) or nameof(CanManage) or nameof(IsRefreshing))
        {
            OnPropertyChanged(nameof(ShowCatalogRefreshRetry));
            OnPropertyChanged(nameof(CanAcceptRenameSnapshot));
            OnPropertyChanged(nameof(CanUploadBatch));
            OnPropertyChanged(nameof(CanSaveRename));
            UploadBatchCommand.NotifyCanExecuteChanged();
            SaveRenameCommand.NotifyCanExecuteChanged();
        }
        if (e.PropertyName == nameof(Selection)) OnPropertyChanged(nameof(HasAnyUploadDraft));
        if (e.PropertyName is nameof(Busy) or nameof(IsPreparingFile)) OnPropertyChanged(nameof(CanCancelBatch));
        if (e.PropertyName is nameof(Name) or nameof(Selection) or nameof(Busy) or nameof(IsPreparingFile))
            OnPropertyChanged(nameof(CanCancelUploadSelection));
        switch (e.PropertyName)
        {
            case nameof(Available):
                OnPropertyChanged(nameof(HasAvailable));
                OnPropertyChanged(nameof(NameValidationText));
                OnPropertyChanged(nameof(HasNameError));
                OnPropertyChanged(nameof(CanUpload));
                UploadSelectedCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(ShowCatalogRefreshRetry));
                OnPropertyChanged(nameof(FilteredEmojis));
                OnPropertyChanged(nameof(HasNoSearchResults));
                break;
            case nameof(HasAvailable) or nameof(IsRefreshing) or nameof(CatalogLoadError):
                OnPropertyChanged(nameof(ShowEmptyCatalog));
                OnPropertyChanged(nameof(ShowCatalogLoadError));
                OnPropertyChanged(nameof(OperationMessage));
                break;
        }
        if (e.PropertyName is not (nameof(Busy) or nameof(CanManage) or nameof(IsRefreshing))) return;

        OnPropertyChanged(nameof(CanEditCatalog));
        OnPropertyChanged(nameof(CanUpload));
        UploadSelectedCommand.NotifyCanExecuteChanged();
    }
}
