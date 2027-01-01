using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns opt-in live log observation and a paged view of server file categories.</summary>
public sealed partial class AdministrationViewModel
{
    private bool _applyingStorage;
    private long _storageTotal;
    private int _storagePage, _storagePageSize = 8;
    [ObservableProperty] public partial AdministrationStorageCategory? SelectedStorageCategory { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStorageCleanupConfirmationVisible), nameof(StorageCleanupTitle),
        nameof(StorageCleanupDescription))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmStorageCleanupCommand))]
    private partial AdministrationStorageCategory? StorageCleanupTarget { get; set; }

    public bool IsStorageCleanupConfirmationVisible => StorageCleanupTarget is not null;

    public TextValue StorageCleanupTitle =>
        TextValue.Resource("AdminStorageClearTitle", StorageCleanupTarget?.Name ?? "");

    public TextValue StorageCleanupDescription => StorageCleanupTarget is { } target
        ? TextValue.Resource("AdminStorageClearHelp" + target.Id)
        : string.Empty;

    public ObservableCollection<AdministrationStorageCategory> StorageCategories { get; } = [];
    public ObservableCollection<AdministrationStorageFile> StorageFiles { get; } = [];
    public bool HasStorageFiles => StorageFiles.Count > 0;
    public bool CanPreviousStorage => CanEdit && _storagePage > 0;
    public bool CanNextStorage => CanEdit && (_storagePage + 1L) * _storagePageSize < _storageTotal;

    public TextValue StoragePageSummary => TextValue.Resource("AdminListPage", _storagePage + 1,
        Math.Max(1L, (_storageTotal + _storagePageSize - 1) / _storagePageSize), _storageTotal);

    [RelayCommand(CanExecute = nameof(CanRequestStorageCleanup))]
    private void RequestStorageCleanup(AdministrationStorageCategory category)
    {
        StorageCleanupTarget = category;
    }

    private bool CanRequestStorageCleanup(AdministrationStorageCategory? category)
    {
        return CanEdit && Client.CanOpenSection("fileLimits") && ShowFileLimits && category is { Value.Count: > 0 } &&
               StorageCategories.Contains(category);
    }

    [RelayCommand]
    private void CancelStorageCleanup()
    {
        StorageCleanupTarget = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmStorageCleanup))]
    private Task ConfirmStorageCleanupAsync()
    {
        if (StorageCleanupTarget is not { } target || !CanConfirmStorageCleanup) return Task.CompletedTask;
        StorageCleanupTarget = null;
        return RunAsync(async () =>
        {
            try
            {
                await Client.ExecuteAsync((api, address, token, ct) =>
                    api.ClearAdminStorageAsync(address, token, target.Id, ct), _lifetime.Token);
            }
            finally
            {
                await LoadFilesAsync(true);
            }

            Status = TextValue.Resource("AdminStorageCleared", target.Name);
        });
    }

    private bool CanConfirmStorageCleanup => CanRequestStorageCleanup(StorageCleanupTarget);


    partial void OnSelectedStorageCategoryChanged(AdministrationStorageCategory? value)
    {
        if (!_applyingStorage && value is not null && CanEdit)
            _ = RunAsync(() => LoadStorageAsync(value.Id));
    }

    private async Task LoadStorageAsync(string? category = null, int page = 0)
    {
        category ??= SelectedStorageCategory?.Id ?? "catalog";
        var result = await Client.ExecuteAsync((api, address, token, ct) =>
            api.GetAdminStorageAsync(address, token, category, page, ct), _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !Client.CanOpenSection("fileLimits")) return;
        _applyingStorage = true;
        try
        {
            StorageCategories.ReplaceWith(result.Categories.Select(value => new AdministrationStorageCategory(value)));
            SelectedStorageCategory = StorageCategories.FirstOrDefault(value => value.Id == category);
            StorageFiles.ReplaceWith(result.Items.Select(value => new AdministrationStorageFile(value)));
            _storageTotal = result.Total;
            _storagePage = result.Page;
            _storagePageSize = result.PageSize;
        }
        finally
        {
            _applyingStorage = false;
        }

        foreach (var name in new[]
                 {
                     nameof(HasStorageFiles), nameof(StoragePageSummary), nameof(CanPreviousStorage),
                     nameof(CanNextStorage)
                 }) OnPropertyChanged(name);
        PreviousStorageCommand.NotifyCanExecuteChanged();
        NextStorageCommand.NotifyCanExecuteChanged();
        RequestStorageCleanupCommand.NotifyCanExecuteChanged();
        ConfirmStorageCleanupCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPreviousStorage))]
    private Task PreviousStorageAsync()
    {
        return RunAsync(() => LoadStorageAsync(page: _storagePage - 1));
    }

    [RelayCommand(CanExecute = nameof(CanNextStorage))]
    private Task NextStorageAsync()
    {
        return RunAsync(() => LoadStorageAsync(page: _storagePage + 1));
    }
}
