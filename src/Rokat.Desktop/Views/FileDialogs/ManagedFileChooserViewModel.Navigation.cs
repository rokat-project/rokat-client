using System.Threading.Channels;
using Avalonia.Threading;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.FileDialogs;

internal enum FileDialogSort { Name, Modified, Type, Size }

internal sealed partial class ManagedFileChooserViewModel
{
    private List<ManagedFileChooserItemViewModel> _contents = [];
    private CancellationTokenSource? _navigation;
    private CancellationTokenSource? _refresh;
    private FileDialogSort _sort;
    private bool _descending;
    private bool _resolvingPath;
    private string? _selectPath;

    public string Location { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string AddressText
    {
        get;
        set
        {
            if (!SetProperty(ref field, value ?? string.Empty)) return;
            _selectPath = null;
            InvalidateValidation();
            OnPropertyChanged(nameof(ActionText));
            OnPropertyChanged(nameof(CanOk));
        }
    } = string.Empty;
    public bool AddressEdited => AddressText != Location;
    public event Action<ManagedFileChooserItemViewModel>? FileLocated;
    public bool FilterPending => _refresh is not null;
    public bool CanGoUp => Path.GetDirectoryName(Location) is { Length: > 0 };
    public bool Loading { get; private set => SetProperty(ref field, value); } = true;
    public bool LoadingLinks { get; private set => SetProperty(ref field, value); } = true;
    public bool AccessFailed { get; private set => SetProperty(ref field, value); }
    public bool IsEmpty => !Loading && !AccessFailed && Items.Count == 0 && !HasSearch;
    public string EmptyText => Strings.Get(SelectingFolder ? "FileDialogNoSubfolders" :
        _contents.Count > 0 ? "FileDialogNoMatchingType" : "UiThisFolderIsEmpty");
    public bool NoMatches => !Loading && !AccessFailed && Items.Count == 0 && HasSearch;
    public bool HasSearch => Search.Length > 0;

    public string Search
    {
        get;
        set
        {
            if (!SetProperty(ref field, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasSearch));
            _selectPath = null;
            InvalidateValidation();
            if (!_resolvingPath) RefreshFilter();
        }
    } = string.Empty;

    public void Start()
    {
        if (_lifetime.IsCancellationRequested) return;
        _ = LoadQuickLinksAsync(_lifetime.Token);
        Navigate(null);
    }

    private async Task LoadQuickLinksAsync(CancellationToken token)
    {
        try
        {
            await foreach (var batch in ReadAsync(ManagedFileChooserSources.GetQuickLinks(token), 1, token))
            {
                if (token.IsCancellationRequested) return;
                QuickLinks.AddRange(batch);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (IsFileSystemError(e))
        {
            // Keep any available shortcuts and allow direct navigation through the address bar.
        }
        finally { LoadingLinks = false; }
    }

    public void GoUp()
    {
        if (Path.GetDirectoryName(Location) is { Length: > 0 } parent) Navigate(parent);
    }

    // Keep the previous directory and selection usable until the typed path has been checked.
    public void ApplyAddress(bool confirm)
    {
        if (IsChecking || _lifetime.IsCancellationRequested) return;
        var address = AddressText;
        var current = Location;
        var filter = SelectedFilter;
        _ = CheckAsync(token =>
        {
            if (string.IsNullOrWhiteSpace(address)) throw new IOException();
            var input = address is ['"', .., '"'] ? address[1..^1] : address;
            var path = Path.GetFullPath(input, current.Length == 0 ?
                ManagedFileChooserSources.GetInitialDirectory(_startLocation) : current);
            var attributes = File.GetAttributes(path);
            var directory = attributes.HasFlag(FileAttributes.Directory);
            if (!directory && (SelectingFolder || (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                filter?.Match(Path.GetFileName(path)) == false))
                throw new IOException();
            var folder = directory ? path : Path.GetDirectoryName(path) ?? throw new IOException();
            token.ThrowIfCancellationRequested();
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
            return (Folder: folder, File: directory ? null : path);
        }, target =>
        {
            if (SavingFile && target.File is not null) FileName = Path.GetFileName(target.File);
            Navigate(target.Folder, resolved: true, selectPath: confirm ? null : target.File);
            if (!confirm) return;
            if (SavingFile) Save();
            else if (SelectingFolder) Validate([target.Folder]);
            else if (target.File is not null) Validate([target.File]);
        }, "FileDialogInvalidPath");
    }

    public void Navigate(string? directory) => Navigate(directory, false, null);

    private void Navigate(string? directory, bool resolved, string? selectPath)
    {
        if (_lifetime.IsCancellationRequested) return;
        _navigation?.Cancel();
        _refresh?.Cancel();
        _refresh = null;
        _selectPath = null;
        _resolvingPath = true;
        AddressText = Location;
        InvalidateValidation();
        Select([]);
        _contents = [];
        Items.Clear();
        ShowPreview = false;
        Loading = true;
        AccessFailed = false;
        Search = string.Empty;
        NotifyState();
        _navigation = new CancellationTokenSource();
        _ = LoadFolderAsync(directory, _navigation, resolved, selectPath);
    }

    private async Task LoadFolderAsync(string? directory, CancellationTokenSource navigation, bool resolved, string? selectPath)
    {
        var token = navigation.Token;
        try
        {
            var start = _startLocation;
            var current = Location;
            var path = resolved ? directory! : await Task.Run(() => directory == null
                ? ManagedFileChooserSources.GetInitialDirectory(start)
                : Path.GetFullPath(directory, current.Length == 0 ? ManagedFileChooserSources.GetInitialDirectory(start) : current),
                token).WaitAsync(token);
            if (token.IsCancellationRequested) return;
            var keepEdit = AddressEdited;
            Location = Path.TrimEndingDirectorySeparator(path);
            if (!keepEdit) AddressText = Location;
            _selectPath = selectPath;
            _resolvingPath = false;
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(ActionText));
            OnPropertyChanged(nameof(CanOk));

            var children = ManagedFileChooserSources.GetChildren(Location, SelectingFolder, token);
            await foreach (var batch in ReadAsync(children, 512, token))
            {
                if (token.IsCancellationRequested) return;
                _contents.AddRange(batch);
                if (_refresh is null)
                {
                    var visible = !HasSearch && SelectedFilter is null ? batch :
                        batch.Where(i => Matches(i, Search, SelectedFilter)).ToArray();
                    Items.AddRange(visible);
                    if (!ShowPreview && visible.Any(i => i.ImagePath != null)) ShowPreview = true;
                }
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            if (!token.IsCancellationRequested) RefreshFilter(complete: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (IsFileSystemError(e))
        {
            if (token.IsCancellationRequested) return;
            if (directory is null && _startLocation is not null)
            {
                _startLocation = null;
                Navigate(null);
                return;
            }
            _refresh?.Cancel();
            _contents.Clear();
            Items.Clear();
            Select([]);
            AccessFailed = true;
            ShowPreview = false;
        }
        finally
        {
            if (_navigation == navigation)
            {
                _navigation = null;
                _resolvingPath = false;
                Loading = _refresh is not null;
                NotifyState();
            }
            navigation.Dispose();
        }
    }

    private void SelectAddressedFile()
    {
        if (_selectPath is null) return;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var file = Items.FirstOrDefault(i => i.Path.Equals(_selectPath, comparison));
        _selectPath = null;
        if (file is null)
        {
            ErrorText = Strings.Get("FileDialogInvalidPath");
            return;
        }
        Select([file]);
        FileLocated?.Invoke(file);
    }

    // Bound pending batches. Cancellation releases the window even if the OS is still in MoveNext.
    internal static IAsyncEnumerable<ManagedFileChooserItemViewModel[]> ReadAsync(
        IEnumerable<ManagedFileChooserItemViewModel> source, int batchSize, CancellationToken token)
    {
        var queue = Channel.CreateBounded<ManagedFileChooserItemViewModel[]>(2);
        _ = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                foreach (var batch in source.Chunk(batchSize))
                {
                    token.ThrowIfCancellationRequested();
                    await queue.Writer.WriteAsync(batch, token);
                }
                queue.Writer.TryComplete();
            }
            catch (Exception error) { queue.Writer.TryComplete(error); }
        });
        return queue.Reader.ReadAllAsync(token);
    }

    public void Sort(FileDialogSort column)
    {
        _descending = column == _sort && !_descending;
        _sort = column;
        RefreshFilter();
        OnPropertyChanged(nameof(NameHeader));
        OnPropertyChanged(nameof(ModifiedHeader));
        OnPropertyChanged(nameof(TypeHeader));
        OnPropertyChanged(nameof(SizeHeader));
        OnPropertyChanged(nameof(SortHeader));
    }

    public string NameHeader => Header(FileDialogSort.Name, "UiName");
    public string ModifiedHeader => Header(FileDialogSort.Modified, "FileDialogModified");
    public string TypeHeader => Header(FileDialogSort.Type, "FileDialogType");
    public string SizeHeader => Header(FileDialogSort.Size, "GameOverlayScale");
    public string SortHeader => _sort switch
    {
        FileDialogSort.Modified => ModifiedHeader,
        FileDialogSort.Size => SizeHeader,
        FileDialogSort.Type => TypeHeader,
        _ => NameHeader
    };
    private string Header(FileDialogSort column, string key) =>
        Strings.Get(key) + (column != _sort ? "" : _descending ? " ↓" : " ↑");

    private static bool Matches(ManagedFileChooserItemViewModel item, string search, ManagedFileChooserFilterViewModel? filter) =>
        (item.IsDirectory || filter?.Match(item.Name) != false) && item.Name.Contains(search, StringComparison.OrdinalIgnoreCase);

    private void RefreshFilter(bool complete = false)
    {
        _refresh?.Cancel();
        if (_lifetime.IsCancellationRequested) return;
        _refresh = new CancellationTokenSource();
        Loading = true;
        NotifyState();
        _ = ApplyFilterAsync(_refresh, complete || _navigation is null);
    }

    private async Task ApplyFilterAsync(CancellationTokenSource refresh, bool complete)
    {
        var token = refresh.Token;
        var search = Search;
        var filter = SelectedFilter;
        var sort = _sort;
        var descending = _descending;
        try
        {
            // A completed listing is never mutated. Only an in-progress enumeration needs a copy.
            IReadOnlyList<ManagedFileChooserItemViewModel> snapshot = complete ? _contents : _contents.ToArray();
            var (result, hasImages) = await Task.Run(() =>
            {
                var matches = snapshot.Where(i =>
                {
                    token.ThrowIfCancellationRequested();
                    return Matches(i, search, filter);
                }).OrderByDescending(i => i.IsDirectory);
                var sorted = sort switch
                {
                    FileDialogSort.Modified => By(i => i.Modified),
                    FileDialogSort.Size => By(i => i.Size),
                    FileDialogSort.Type => By(i => i.Type),
                    _ => By(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                };
                if (sort != FileDialogSort.Name)
                    sorted = sorted.ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase);
                var items = sorted.ToList();
                token.ThrowIfCancellationRequested();
                return (items, items.Any(i => i.ImagePath != null));

                IOrderedEnumerable<ManagedFileChooserItemViewModel> By<T>(Func<ManagedFileChooserItemViewModel, T> key,
                    IComparer<T>? comparer = null) => descending
                    ? matches.ThenByDescending(key, comparer) : matches.ThenBy(key, comparer);
            }, token);
            if (token.IsCancellationRequested) return;
            // The directory may have produced more batches during filtering. It is sorted once more on completion.
            for (var index = snapshot.Count; index < _contents.Count; index++)
            {
                var item = _contents[index];
                if (!Matches(item, search, filter)) continue;
                hasImages |= item.ImagePath != null;
                result.Add(item);
            }

            ShowPreview = hasImages;
            if (Items.SequenceEqual(result))
            {
                if (complete) SelectAddressedFile();
                return;
            }
            var selected = _selectedItems.Where(i => Matches(i, search, filter)).ToArray();
            ResettingItems = true;
            try
            {
                Items.Clear();
                Items.AddRange(result);
                Select(selected);
                ItemsReset?.Invoke();
            }
            finally { ResettingItems = false; }
            if (complete) SelectAddressedFile();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_refresh == refresh)
            {
                _refresh = null;
                Loading = _navigation is not null;
                NotifyState();
            }
            refresh.Dispose();
        }
    }

    public bool ResettingItems { get; private set; }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(CanOk));
    }
}
