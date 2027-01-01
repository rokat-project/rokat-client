using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns one server's local emoji catalog and bounded image reads, including deletion fallbacks.</summary>
public sealed partial class ServerEmojiCatalogViewModel : ObservableObject, IDisposable
{
    private readonly AdministrationClient? _client;
    private readonly IServerEmojiApi _api;
    private readonly Uri _address;
    private readonly Func<string>? _token;
    private readonly Func<bool>? _canManage;
    private Guid? _ownerId;
    private long _ownerGeneration;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<Guid, Task<ProfileAvatarContent>> _content = new();
    private (Dictionary<string, ServerEmojiDto> Names, Dictionary<string, ServerEmojiDto> Keys)? _indexes;
    private long _generation;
    private bool _disposed;
    private UploadServerEmojiRequest? _uploadAttempt;
    private readonly Dictionary<Guid, DeleteServerEmojiRequest> _deleteAttempts = [];
    private long _selectionGeneration;
    private string? _selectedSourcePath;
    private CancellationTokenSource? _fileRead;
    private bool _catalogRequested;
    private long _lastRefresh;
    private Guid[] _recentIds = [];
    private Action<Guid[]>? _saveRecents;

    public ServerEmojiCatalogViewModel(AdministrationClient client, IServerEmojiApi api)
    {
        _client = client;
        _ownerId = client.CurrentUserId;
        _api = api;
        _address = client.Address;
        Items.CollectionChanged += OnItemsChanged;
        client.StateChanged += OnAccessChanged;
    }

    public ServerEmojiCatalogViewModel(IServerEmojiApi api, Uri address, Func<string> token, Func<bool> canManage)
    {
        _api = api;
        _address = address;
        _token = token;
        _canManage = canManage;
        Items.CollectionChanged += OnItemsChanged;
    }

    public ObservableCollection<ServerEmojiDto> Items { get; } = [];
    public IEnumerable<ServerEmojiDto> Available => Items.Where(x => x.DeletedAt is null);

    /// <summary>Finds the first active emoji with this name, ignoring case.</summary>
    internal ServerEmojiDto? FindActiveByName(ReadOnlySpan<char> name)
    {
        if (_disposed) return null;
        var names = GetIndexes().Names.GetAlternateLookup<ReadOnlySpan<char>>();
        return names.TryGetValue(name, out var emoji) ? emoji : null;
    }

    /// <summary>Finds an emoji by its wire key, including deleted entries used as fallbacks.</summary>
    internal ServerEmojiDto? FindByKey(string reactionKey)
    {
        if (_disposed) return null;
        return GetIndexes().Keys.GetValueOrDefault(reactionKey);
    }

    private (Dictionary<string, ServerEmojiDto> Names, Dictionary<string, ServerEmojiDto> Keys) GetIndexes()
    {
        if (_indexes is { } indexes) return indexes;
        var names = new Dictionary<string, ServerEmojiDto>(Items.Count, StringComparer.OrdinalIgnoreCase);
        var keys = new Dictionary<string, ServerEmojiDto>(Items.Count, StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (item.DeletedAt is null) names.TryAdd(item.Name, item);
            keys.TryAdd(item.ReactionKey, item);
        }

        _indexes = (names, keys);
        return _indexes.Value;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args) => _indexes = null;

    private void UpdateConfirmedEmoji(ServerEmojiDto confirmed)
    {
        for (var index = 0; index < Items.Count; index++)
        {
            if (Items[index].Id != confirmed.Id) continue;
            if (Items[index].Version <= confirmed.Version) Items[index] = confirmed;
            return;
        }
        Items.Add(confirmed);
    }

    internal IEnumerable<ServerEmojiDto> Recent =>
        _recentIds.Join(Available, id => id, item => item.Id, (_, item) => item);

    internal void ConfigureRecents(Guid[]? ids, Action<Guid[]> save)
    {
        _recentIds = [.. (ids ?? []).Distinct().Take(EmojiRecentStore.MaximumCount)];
        _saveRecents = save;
    }

    internal bool TryRemember(Guid id)
    {
        if (_disposed || !Available.Any(item => item.Id == id)) return false;
        // Replace the array so that queued preference snapshots keep their original order.
        _recentIds = [id, .. _recentIds.Where(previous => previous != id).Take(EmojiRecentStore.MaximumCount - 1)];
        _saveRecents?.Invoke(_recentIds);
        return true;
    }

    public IEnumerable<ServerEmojiDto> FilteredEmojis => Available.Where(item =>
        string.IsNullOrWhiteSpace(SearchQuery) ||
        item.Name.Contains(SearchQuery.Trim(), StringComparison.OrdinalIgnoreCase));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredEmojis), nameof(HasNoSearchResults))]
    public partial string SearchQuery { get; set; } = string.Empty;

    public bool HasNoSearchResults => HasAvailable && !FilteredEmojis.Any();
    public bool ShowEmptyCatalog => !HasAvailable && !IsRefreshing && CatalogLoadError is null;
    public bool ShowCatalogLoadError => !HasAvailable && !IsRefreshing && CatalogLoadError is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCatalogRefreshRetry))]
    public partial TextValue? CatalogLoadError { get; private set; }
    public bool ShowCatalogRefreshRetry => HasAvailable && CatalogLoadError is not null && !IsRefreshing && CanManage;

    public TextValue? OperationMessage
    {
        get
        {
            if (Busy) return TextValue.Resource(IsPreparingFile ? "ServerEmojiPreparing" :
                IsRefreshing ? "ServerEmojiLoading" : "ServerEmojiWorking");
            return ShowCatalogLoadError && ReferenceEquals(Status, CatalogLoadError) ? null : Status;
        }
    }

    public bool CanManage => !_disposed && (_client is null
        ? _canManage?.Invoke() == true
        : _ownerId == _client.CurrentUserId && _client.CanOpenSection("appearance"));
    private bool IsOwnerCurrent => _client is null || _ownerId == _client.CurrentUserId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameValidationText), nameof(HasNameError), nameof(CanUpload))]
    [NotifyCanExecuteChangedFor(nameof(UploadSelectedCommand))]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpload), nameof(OperationMessage))]
    [NotifyCanExecuteChangedFor(nameof(UploadSelectedCommand))]
    public partial bool Busy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperationMessage))]
    public partial TextValue Status { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool StatusIsError { get; private set; }

    [RelayCommand]
    private void DismissStatus()
    {
        Status = string.Empty;
        StatusIsError = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperationMessage))]
    public partial bool IsPreparingFile { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInitialLoading))]
    public partial bool IsRefreshing { get; private set; }

    public bool IsInitialLoading => IsRefreshing && Items.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedPreview), nameof(SelectedFileName),
        nameof(SelectedFileDescription), nameof(CanUpload), nameof(NameValidationText), nameof(HasNameError))]
    [NotifyCanExecuteChangedFor(nameof(UploadSelectedCommand))]
    public partial ServerEmojiImageSelection? Selection { get; private set; }

    partial void OnSelectionChanged(ServerEmojiImageSelection? value)
    {
        if (value is null) _selectedSourcePath = null;
    }

    public bool HasSelection => Selection is not null;
    public ProfileAvatarContent? SelectedPreview => Selection?.Content;
    public string SelectedFileName => Selection?.FileName ?? string.Empty;

    public TextValue SelectedFileDescription => Selection is { } file
        ? TextValue.Resource("ServerEmojiSelectedDetails", Math.Ceiling(file.Content.Bytes.Length / 1024d), file.Width,
            file.Height)
        : string.Empty;

    private bool SingleNameTaken => Selection is { } image && UploadNameTaken(Name, image, _uploadAttempt);
    public bool HasNameError => (HasSelection || Name.Length > 0) &&
        (!ServerEmojiNamePolicy.IsValid(Name) || SingleNameTaken);
    public TextValue NameValidationText => SingleNameTaken ? TextValue.Resource("ServerEmojiNameConflict") :
        HasNameError ? TextValue.Resource("ServerEmojiNameHelp") : string.Empty;
    public bool CanUpload => CanEditCatalog && HasSelection && !HasNameError;

    private Task<T> CallAsync<T>(Func<IServerEmojiApi, Uri, string, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        return _client is not null
            ? _client.ExecuteAsync((_, address, token, tokenCt) =>
                action(_api, address, token, tokenCt), ct)
            : action(_api, _address, _token!(), ct);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_disposed || !IsOwnerCurrent || (_client is null && IsRefreshing)) return;
        _catalogRequested = true;
        _lastRefresh = Environment.TickCount64;
        var generation = ++_generation;
        IsRefreshing = true;
        if (ReferenceEquals(Status, CatalogLoadError)) DismissStatus();
        CatalogLoadError = null;
        try
        {
            var catalog = await CallAsync((api, address, token, ct) => api.GetServerEmojisAsync(address, token, ct),
                _lifetime.Token);
            if (_disposed || !IsOwnerCurrent || generation != _generation) return;
            Items.Clear();
            foreach (var item in catalog.Emojis) Items.Add(item);
            ValidateDrafts();
            ReconcileRename();
            var availableIds = Items.Where(item => item.DeletedAt is null).Select(item => item.Id).ToHashSet();
            foreach (var entry in _content)
                if (entry.Value.IsFaulted || !availableIds.Contains(entry.Key))
                    _content.TryRemove(entry);
            OnPropertyChanged(nameof(Available));
            OnPropertyChanged(nameof(CanManage));
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception error)
        {
            if (_disposed || !IsOwnerCurrent || generation != _generation) return;
            ShowFailure(error);
            CatalogLoadError = Status;
        }
        finally
        {
            if (generation == _generation) IsRefreshing = false;
        }
    }

    internal void RequestForDisplay()
    {
        if (!_catalogRequested) _ = RefreshAsync();
    }

    /// <summary>Retry transient failures and pick up catalog changes while typing, without polling idle chats.</summary>
    internal void RequestForInput()
    {
        var refreshAfter = CatalogLoadError is null ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(5);
        if (!IsRefreshing && (!_catalogRequested || Environment.TickCount64 - _lastRefresh >= refreshAfter.TotalMilliseconds))
            _ = RefreshAsync();
    }

    private void ShowLocalFailure()
    {
        ShowFailure(new IOException());
    }

    internal void ClearUploadSelection(bool preserveAttempt = false)
    {
        _selectionGeneration++;
        _fileRead?.Cancel();
        if (!preserveAttempt) _uploadAttempt = null;
        Name = string.Empty;
        Selection = null;
        if (IsPreparingFile) IsPreparingFile = Busy = false;
    }

    public bool CanCancelUploadSelection => (_batchRead is null && IsPreparingFile) ||
        (!Busy && !HasUploadDrafts && (HasSelection || Name.Length > 0));

    [RelayCommand]
    private void CancelUploadSelection()
    {
        if (CanCancelUploadSelection)
        {
            _batchRead?.Cancel();
            ClearUploadSelection(preserveAttempt: true);
        }
    }

    public async Task SelectFileAsync(string path)
    {
        if (!CanEditCatalog) return;
        var generation = ++_selectionGeneration;
        Selection = null;
        Busy = true;
        IsPreparingFile = true;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _fileRead = read;
        try
        {
            var selection = await ServerEmojiImageProcessor.ReadAsync(path, read.Token);
            if (_disposed || generation != _selectionGeneration || !CanManage) return;
            _selectedSourcePath = path;
            Selection = selection;
            if (string.IsNullOrWhiteSpace(Name)) Name = ServerEmojiNamePolicy.Suggest(selection.FileName);
            Status = string.Empty;
            StatusIsError = false;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (generation == _selectionGeneration) ShowFailure(error);
        }
        finally
        {
            if (ReferenceEquals(_fileRead, read)) _fileRead = null;
            if (generation == _selectionGeneration)
            {
                IsPreparingFile = false;
                Busy = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanUpload))]
    private async Task UploadSelectedAsync()
    {
        if (!CanUpload || Selection is not { } selected) return;
        var generation = _selectionGeneration;
        var ownerGeneration = _ownerGeneration;
        Busy = true;
        try
        {
            var name = Name;
            var bytes = selected.Content.Bytes;
            _uploadAttempt = GetUploadAttempt(_uploadAttempt, name, bytes);
            var attempt = _uploadAttempt;
            await CallAsync((api, address, token, ct) => api.UploadServerEmojiAsync(address, token,
                attempt, ct), _lifetime.Token);
            if (generation != _selectionGeneration || _disposed) return;
            _uploadAttempt = null;
            Selection = null;
            Name = string.Empty;
            await RefreshAsync();
            if (generation != _selectionGeneration || _disposed) return;
            Status = TextValue.Resource(CatalogLoadError is not null ? "ServerEmojiAddedRefreshFailed" : "ServerEmojiAdded",
                name);
            StatusIsError = CatalogLoadError is not null;
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception error)
        {
            if (generation == _selectionGeneration && !_disposed) ShowFailure(error, true);
        }
        finally
        {
            if (ownerGeneration == _ownerGeneration) Busy = false;
        }
    }

    public async Task DeleteAsync(ServerEmojiDto? emoji)
    {
        if (!CanManage || Busy || emoji is null || emoji.DeletedAt.HasValue) return;
        var ownerGeneration = _ownerGeneration;
        Busy = true;
        try
        {
            await CallAsync(async (api, address, token, ct) =>
            {
                if (!_deleteAttempts.TryGetValue(emoji.Id, out var attempt) || attempt.ExpectedVersion != emoji.Version)
                    _deleteAttempts[emoji.Id] = attempt = new DeleteServerEmojiRequest(Guid.NewGuid(), emoji.Version);
                await api.DeleteServerEmojiAsync(address, token, emoji.Id, attempt, ct);
                if (ownerGeneration != _ownerGeneration) return false;
                _deleteAttempts.Remove(emoji.Id);
                return true;
            }, _lifetime.Token);
            if (ownerGeneration != _ownerGeneration || !CanManage) return;
            _content.TryRemove(emoji.Id, out _);
            await RefreshAsync();
            if (ownerGeneration != _ownerGeneration || !CanManage) return;
            if (CatalogLoadError is null)
            {
                Status = TextValue.Resource("ServerEmojiRemoved", emoji.Name);
                StatusIsError = false;
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception error)
        {
            if (ownerGeneration == _ownerGeneration && CanManage) ShowFailure(error);
        }
        finally
        {
            if (ownerGeneration == _ownerGeneration) Busy = false;
        }
    }

    private void ShowFailure(Exception error, bool uploading = false)
    {
        Serilog.Log.Logger.WriteSafeFailure(error, "ServerEmojiCatalog");
        StatusIsError = true;
        Status = FailureText(error, uploading);
    }

    private static TextValue FailureText(Exception error, bool uploading = false) => error switch
    {
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.FileSize } => TextValue.Resource(
            "ServerEmojiFileTooLarge"),
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.Dimensions } => TextValue.Resource(
            "ServerEmojiDimensionsInvalid"),
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.Format } => TextValue.Resource(
            "ServerEmojiFormatInvalid"),
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.Animation } => TextValue.Resource(
            "ServerEmojiAnimationInvalid"),
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.Complexity } => TextValue.Resource(
            "ServerEmojiAnimationTooComplex"),
        ServerEmojiImageException { Reason: ServerEmojiImageFailure.Busy } => TextValue.Resource(
            "ServerEmojiProcessingBusy"),
        ServerEmojiImageException => TextValue.Resource("ServerEmojiImageInvalid"),
        AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } => TextValue.Resource(
            "ServerEmojiConnectionFailed"),
        AppApiException { ServerCode: ApiErrorCodes.Forbidden } =>
            TextValue.Resource("ServerEmojiPermissionDenied"),
        AppApiException { ServerCode: ApiErrorCodes.Conflict } when uploading => TextValue.Resource(
            "ServerEmojiNameConflict"),
        AppApiException { ServerCode: ApiErrorCodes.Conflict } => TextValue.Resource("ServerEmojiCatalogChanged"),
        AppApiException { ServerCode: ApiErrorCodes.FileQuotaExceeded } => TextValue.Resource(
            "UiTheServerFileStorageQuotaIsExhausted"),
        AppApiException { ServerCode: ApiErrorCodes.ServerEmojiAnimationTooComplex } =>
            TextValue.Resource("ServerEmojiAnimationTooComplex"),
        AppApiException { ServerCode: ApiErrorCodes.ServerEmojiProcessingBusy } =>
            TextValue.Resource("ServerEmojiProcessingBusy"),
        AppApiException { IsRateLimited: true } => TextValue.Resource("ConnectionError_RateLimited"),
        AppApiException { StatusCode: 413 } => TextValue.Resource("ServerEmojiRequestTooLarge"),
        AppApiException { ServerCode: ApiErrorCodes.InvalidRequest } => TextValue.Resource(
            "ServerEmojiServerRejected"),
        IOException or UnauthorizedAccessException => TextValue.Resource("ServerEmojiFileUnavailable"),
        _ => TextValue.Resource("ServerEmojiFailed")
    };

    public Task<ProfileAvatarContent> ReadAsync(ServerEmojiDto emoji, CancellationToken token)
    {
        if (_disposed || emoji.DeletedAt.HasValue || !Items.Any(x => x.Id == emoji.Id && x.DeletedAt is null))
            throw new OperationCanceledException(token);
        var task = _content.GetOrAdd(emoji.Id, _ => LoadAsync());
        return AwaitAsync();

        async Task<ProfileAvatarContent> LoadAsync()
        {
            var bytes = await CallAsync(
                (api, address, access, ct) => api.ReadServerEmojiAsync(address, access, emoji.Id, ct), _lifetime.Token);
            if (bytes.Length is < 1 or > ServerEmojiLimits.MaximumUploadBytes)
                throw new InvalidDataException();
            var content = new ProfileAvatarContent(emoji.ContentType, bytes);
            // Warm and validate the shared first frame once per emoji, so reactions and
            // pickers do not each scan native GIF metadata. A deterministic invalid image
            // remains a named fallback until the catalog is refreshed.
            using var validated = await ClientCache.Shared.ReadProfileImageAsync(content, _lifetime.Token,
                serverEmoji: true);
            return content;
        }

        async Task<ProfileAvatarContent> AwaitAsync()
        {
            try
            {
                return await task.WaitAsync(token);
            }
            catch (Exception error) when (error is InvalidDataException or ServerEmojiImageException)
            {
                // Retain deterministic validation failures until an explicit catalog refresh.
                throw;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !task.IsCanceled)
            {
                // A disappearing view must not evict an in-flight shared load.
                throw;
            }
            catch
            {
                _content.TryRemove(new KeyValuePair<Guid, Task<ProfileAvatarContent>>(emoji.Id, task));
                throw;
            }
        }
    }

    internal void OnAccessChanged(object? sender, EventArgs args)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) OnAccessChanged(sender, args);
            });
            return;
        }

        var owner = _client?.CurrentUserId;
        var ownerChanged = _client is not null && _ownerId != owner;
        if (ownerChanged) _ownerId = owner;
        OnPropertyChanged(nameof(CanManage));
        OnPropertyChanged(nameof(CanUpload));
        UploadSelectedCommand.NotifyCanExecuteChanged();
        if (CanManage && !ownerChanged) return;
        var wasRequested = _catalogRequested;
        _ownerGeneration++;
        _generation++;
        _catalogRequested = false;
        CatalogLoadError = null;
        Status = string.Empty;
        StatusIsError = false;
        Items.Clear();
        OnPropertyChanged(nameof(Available));
        PendingDeletion = null;
        _content.Clear();
        ClearUploadSelection();
        ClearBatchDrafts();
        ClearRename();
        _uploadAttempt = null;
        _deleteAttempts.Clear();
        Busy = false;
        IsRefreshing = false;
        if (CanManage && wasRequested) _ = RefreshAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearUploadSelection();
        ClearBatchDrafts();
        ClearRename();
        if (_client is not null) _client.StateChanged -= OnAccessChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _content.Clear();
        Items.Clear();
        Items.CollectionChanged -= OnItemsChanged;
        _indexes = null;
    }
}
