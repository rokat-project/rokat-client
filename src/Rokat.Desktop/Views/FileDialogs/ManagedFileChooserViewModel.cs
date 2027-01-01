// Adapted from Avalonia.Dialogs/Internal/ManagedFileChooserViewModel.cs, Avalonia 12.2.2 (544998eeb).
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Owns selection, file type rules and confirmation for the managed desktop picker.</summary>
internal sealed partial class ManagedFileChooserViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string? _defaultExtension;
    private string? _startLocation;
    private CancellationTokenSource? _validation;
    private ManagedFileChooserItemViewModel[] _selectedItems = [];
    private string? OverwritePath
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(OverwriteName));
        }
    }

    public event Action<string[]>? CompleteRequested;
    public event Action? ItemsReset;
    public string? OverwriteName => Path.GetFileName(OverwritePath);
    public bool OverwriteConfirmed { get; private set; }

    public ManagedFileChooserViewModel(PickerOptions options, string? initialDirectory = null)
    {
        _startLocation = initialDirectory ?? options.SuggestedStartLocation?.TryGetLocalPath();
        SelectingFolder = options is FolderPickerOpenOptions;
        SavingFile = options is FilePickerSaveOptions;
        SelectionMode = options is FilePickerOpenOptions { AllowMultiple: true }
            or FolderPickerOpenOptions { AllowMultiple: true } ? SelectionMode.Multiple : SelectionMode.Single;
        Title = options.Title ?? Strings.Get(SelectingFolder ? "FileDialogChooseFolder"
            : SavingFile ? "FileDialogSave" : ShowSelectionSummary ? "FileDialogOpenFiles" : "FileDialogOpen");

        var fileTypes = options switch
        {
            FilePickerOpenOptions open => open.FileTypeFilter,
            FilePickerSaveOptions save => save.FileTypeChoices,
            _ => null
        };
        Filters = fileTypes?.Select(f => new ManagedFileChooserFilterViewModel(f)).ToArray() ?? [];
        SelectedFilter = Filters.FirstOrDefault();
        if (options is FilePickerSaveOptions saving)
        {
            _defaultExtension = saving.DefaultExtension;
            FileName = saving.SuggestedFileName ?? string.Empty;
        }
    }

    public string Title { get; }
    public bool SelectingFolder { get; }
    public bool SavingFile { get; }
    public SelectionMode SelectionMode { get; }
    public ManagedFileChooserFilterViewModel[] Filters { get; }
    public bool ShowFilters => Filters.Length > 1;
    public bool FixedFilter => Filters.Length == 1;
    public AvaloniaList<ManagedFileChooserItemViewModel> QuickLinks { get; } = [];
    public AvaloniaList<ManagedFileChooserItemViewModel> Items { get; } = [];
    public IReadOnlyList<ManagedFileChooserItemViewModel> SelectedItems => _selectedItems;
    public bool ShowSelectionSummary => SelectionMode == SelectionMode.Multiple && !SavingFile && !SelectingFolder;
    public string SelectionSummary
    {
        get
        {
            if (!ShowSelectionSummary) return string.Empty;
            var count = 0;
            decimal total = 0;
            foreach (var item in _selectedItems)
            {
                if (item.IsDirectory) continue;
                count++;
                total += item.Size;
            }
            if (count == 0) return string.Format(Strings.Culture, Strings.Get("FileDialogMultiSelectHint"),
                OperatingSystem.IsMacOS() ? "⌘" : "Ctrl");
            return string.Format(Strings.Culture, Strings.Get("FileDialogSelectionSummary"), count,
                total <= long.MaxValue ? AttachmentImageInfo.FormatSize((long)total) : "—");
        }
    }
    public bool IsCardsView { get; set => SetProperty(ref field, value); }
    public bool ShowPreview { get; private set => SetProperty(ref field, value); }
    public ManagedFileChooserItemViewModel? PreviewItem { get; private set => SetProperty(ref field, value); }
    public string? ErrorText { get; private set => SetProperty(ref field, value); }
    public bool IsChecking { get; private set => SetProperty(ref field, value); }

    public ManagedFileChooserFilterViewModel? SelectedFilter
    {
        get;
        set
        {
            if (value is null || !SetProperty(ref field, value) || Location.Length == 0) return;
            _selectPath = null;
            InvalidateValidation();
            if (SavingFile && FileName.Length > 0 && !value.Match(FileName) && value.GetExtension(_defaultExtension) is { } ext)
                FileName = Path.ChangeExtension(FileName, ext);
            RefreshFilter();
        }
    }

    public string FileName
    {
        get;
        set
        {
            if (!SetProperty(ref field, value ?? string.Empty)) return;
            _selectPath = null;
            InvalidateValidation();
            OnPropertyChanged(nameof(CanOk));
        }
    } = string.Empty;

    public string ActionText => !AddressEdited && ShowSelectionSummary && _selectedItems.Length > 1 &&
                                _selectedItems.All(item => !item.IsDirectory)
        ? $"{Strings.Get("UiOpen")} ({_selectedItems.Length})"
        : Strings.Get(SelectingFolder ? "FileDialogChooseFolder"
            : SavingFile && (AddressEdited || !FolderSelected) ? "UiSave" : "UiOpen");

    private bool FolderSelected => _selectedItems is [{ IsDirectory: true }];
    public bool CanOk => !IsChecking && (AddressEdited ? !string.IsNullOrWhiteSpace(AddressText) :
        !_resolvingPath && Location.Length != 0 && !AccessFailed && !FilterPending &&
        (SelectingFolder || FolderSelected || (SavingFile ? !string.IsNullOrWhiteSpace(FileName)
            : _selectedItems.Length != 0 && _selectedItems.All(i => !i.IsDirectory))));

    public void Select(ManagedFileChooserItemViewModel[] selection, ManagedFileChooserItemViewModel? added = null)
    {
        if (_selectedItems.SequenceEqual(selection)) return;
        _selectPath = null;
        _selectedItems = selection;
        InvalidateValidation();
        var preferred = added ?? PreviewItem;
        PreviewItem = preferred is not null && selection.Contains(preferred) ? preferred : selection.LastOrDefault();
        if (SavingFile && selection is [{ IsDirectory: false } item]) FileName = item.Name;
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(CanOk));
    }

    public void Activate(ManagedFileChooserItemViewModel item)
    {
        if (FilterPending || !Matches(item, Search, SelectedFilter)) return;
        AddressText = Location;
        if (item.IsDirectory)
            Navigate(item.Path);
        else
        {
            if (!_selectedItems.Contains(item) || SavingFile) Select([item]);
            if (SavingFile) FileName = item.Name;
            Ok();
        }
    }

    public void Ok()
    {
        if (!CanOk || OverwritePath is not null) return;
        if (AddressEdited)
        {
            ApplyAddress(true);
            return;
        }
        if (!SelectingFolder && FolderSelected)
        {
            Navigate(_selectedItems[0].Path);
            return;
        }

        if (SavingFile) Save();
        else
        {
            if (_selectedItems.Any(item => !Matches(item, Search, SelectedFilter))) return;
            Validate(SelectingFolder && _selectedItems.Length == 0
                ? [Location] : _selectedItems.Select(i => i.Path).ToArray());
        }
    }

    private void Save()
    {
        var name = FileName;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (OperatingSystem.IsWindows() && (name.EndsWith('.') || name.EndsWith(' ') || WindowsFileName.IsReserved(name))))
        {
            ErrorText = Strings.Get("FileDialogInvalidName");
            return;
        }
        if (!Path.HasExtension(name) && (SelectedFilter?.GetExtension(_defaultExtension) ?? _defaultExtension) is { Length: > 0 } ext)
            name = Path.ChangeExtension(name, ext);
        if (SelectedFilter?.Match(name) == false)
        {
            ErrorText = Strings.Get("FileDialogInvalidName");
            return;
        }
        FileName = name;
        Validate([Path.Combine(Location, name)]);
    }

    private void Validate(string[] paths)
    {
        var filter = SelectedFilter;
        OverwriteConfirmed = false;
        _ = CheckAsync(token =>
        {
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!SelectingFolder && filter?.Match(Path.GetFileName(path)) == false) throw new IOException();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) when (SavingFile) { return false; }
                if (attributes.HasFlag(FileAttributes.Directory) != SelectingFolder) throw new IOException();
            }
            return true;
        }, exists =>
        {
            if (SavingFile && exists) OverwritePath = paths[0];
            else CompleteRequested?.Invoke(paths);
        }, "FileDialogUnavailable");
    }

    private async Task CheckAsync<T>(Func<CancellationToken, T> check, Action<T> accept, string errorKey)
    {
        InvalidateValidation();
        var validation = new CancellationTokenSource();
        _validation = validation;
        var token = validation.Token;
        IsChecking = true;
        OnPropertyChanged(nameof(CanOk));
        T result;
        try
        {
            result = await Task.Run(() => check(token), token).WaitAsync(token);
            if (token.IsCancellationRequested) return;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception e) when (IsFileSystemError(e))
        {
            if (!token.IsCancellationRequested) ErrorText = Strings.Get(errorKey);
            return;
        }
        finally
        {
            if (_validation == validation)
            {
                _validation = null;
                IsChecking = false;
                OnPropertyChanged(nameof(CanOk));
            }
            validation.Dispose();
        }
        accept(result);
    }

    public void ConfirmOverwrite(bool replace)
    {
        var path = OverwritePath;
        OverwritePath = null;
        if (replace && path is not null)
        {
            OverwriteConfirmed = true;
            CompleteRequested?.Invoke([path]);
        }
    }

    private void InvalidateValidation()
    {
        _validation?.Cancel();
        OverwritePath = null;
        ErrorText = null;
    }

    private static bool IsFileSystemError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    public void Dispose()
    {
        _lifetime.Cancel();
        _navigation?.Cancel();
        _refresh?.Cancel();
        _validation?.Cancel();
        _lifetime.Dispose();
    }
}
