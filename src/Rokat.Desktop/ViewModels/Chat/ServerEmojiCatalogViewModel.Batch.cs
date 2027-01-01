using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>One editable, independently retryable image in a server emoji upload.</summary>
public sealed partial class ServerEmojiUploadDraft : ObservableObject
{
    internal ServerEmojiUploadDraft(string path, ServerEmojiImageSelection? image, TextValue? error = null)
    {
        SourcePath = path;
        FileName = Path.GetFileName(path);
        Image = image;
        Error = error;
        Name = ServerEmojiNamePolicy.Suggest(FileName);
    }

    public string FileName { get; }
    internal string SourcePath { get; }
    public ServerEmojiImageSelection? Image { get; }
    public ProfileAvatarContent? Preview => Image?.Content;
    public TextValue? Error { get; internal set; }
    public bool HasError => Error is not null;
    public bool Uploaded { get; internal set; }
    public bool HasImage => Image is not null;
    internal UploadServerEmojiRequest? Attempt { get; set; }
    internal bool CanUpload { get; set; }
    internal TextValue? OperationError { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; }

    internal void SetError(TextValue? error)
    {
        if (TextValue.ContentEquals(Error, error)) return;
        Error = error;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

    internal void MarkUploaded()
    {
        Uploaded = true;
        CanUpload = false;
        OnPropertyChanged(nameof(Uploaded));
        SetError(null);
    }
}

/// <summary>Stages multiple images and publishes them independently with stable retry identifiers.</summary>
public sealed partial class ServerEmojiCatalogViewModel
{
    private CancellationTokenSource? _batchRead;
    private int _batchTotal;
    private int _batchProcessed;
    public ObservableCollection<ServerEmojiUploadDraft> UploadDrafts { get; } = [];
    public bool HasUploadDrafts => UploadDrafts.Count > 0;
    public bool ShowUploadBatch => HasUploadDrafts || _batchRead is not null;
    public bool HasAnyUploadDraft => HasUploadDrafts || HasSelection;
    public bool CanUploadBatch => CanEditCatalog && UploadDrafts.Any(item => item.CanUpload);
    public bool CanCancelBatch => !Busy || IsPreparingFile;
    public TextValue BatchProgress => _batchTotal != 0
        ? TextValue.Resource("ServerEmojiBatchProgress", _batchProcessed, _batchTotal)
        : _batchRead is not null ? TextValue.Resource("ServerEmojiPreparing")
        : TextValue.Resource("ServerEmojiBatchReady", UploadDrafts.Count(item => item.CanUpload), UploadDrafts.Count);
    public TextValue BatchActionText => TextValue.Resource("ServerEmojiAddSelected",
        _batchTotal != 0 ? _batchTotal : UploadDrafts.Count(item => item.CanUpload));

    [RelayCommand]
    private async Task ChooseImagesAsync(Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task>? picker)
    {
        if (!CanEditCatalog || picker is null) return;
        var token = _lifetime.Token;
        var generation = _selectionGeneration;
        try
        {
            await picker(token, paths => CanEditCatalog && generation == _selectionGeneration && !token.IsCancellationRequested
                ? StageImagesAsync(paths) : Task.CompletedTask);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (CanManage && !token.IsCancellationRequested) ShowLocalFailure();
        }
    }

    internal async Task StageImagesAsync(IReadOnlyList<string> paths)
    {
        if (!CanEditCatalog || paths.Count == 0) return;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var unreadable = new Dictionary<string, int>(comparer);
        for (var index = 0; index < UploadDrafts.Count; index++)
        {
            var existing = UploadDrafts[index];
            if (existing.HasImage) seen.Add(existing.SourcePath);
            else unreadable[existing.SourcePath] = index;
        }
        if (_selectedSourcePath is not null) seen.Add(_selectedSourcePath);
        var added = paths.Where(seen.Add).ToArray();
        if (added.Length == 0) return;
        if (!HasUploadDrafts && Selection is null && added.Length == 1)
        {
            await SelectFileAsync(added[0]);
            return;
        }

        if (Selection is { } previous)
        {
            var draft = new ServerEmojiUploadDraft(_selectedSourcePath ?? previous.FileName, previous)
            {
                Name = Name,
                Attempt = MatchesUploadAttempt(_uploadAttempt, Name, previous.Content.Bytes) ? _uploadAttempt : null
            };
            AddDraft(draft);
            ClearUploadSelection();
        }
        var generation = ++_selectionGeneration;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _batchRead = read;
        DismissStatus();
        OnPropertyChanged(nameof(ShowUploadBatch));
        OnPropertyChanged(nameof(BatchProgress));
        Busy = IsPreparingFile = true;
        try
        {
            var reserved = GetIndexes().Names.Keys.Concat(UploadDrafts.Where(item => item.HasImage).Select(item => item.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var suffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in added)
            {
                read.Token.ThrowIfCancellationRequested();
                if (generation != _selectionGeneration || !CanManage) return;
                ServerEmojiUploadDraft draft;
                try
                {
                    var image = await ServerEmojiImageProcessor.ReadAsync(path, read.Token);
                    draft = new ServerEmojiUploadDraft(path, image);
                    var basis = draft.Name;
                    var number = suffixes.GetValueOrDefault(basis, 2);
                    while (!reserved.Add(draft.Name))
                    {
                        var suffix = $"_{number++}";
                        draft.Name = basis[..Math.Min(basis.Length, ServerEmojiNamePolicy.MaximumLength - suffix.Length)] + suffix;
                    }
                    suffixes[basis] = number;
                }
                catch (OperationCanceledException) when (read.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    draft = new ServerEmojiUploadDraft(path, null, FailureText(error));
                }
                if (generation != _selectionGeneration || !CanManage) return;
                if (unreadable.TryGetValue(path, out var index))
                {
                    UploadDrafts[index].PropertyChanged -= OnDraftChanged;
                    draft.PropertyChanged += OnDraftChanged;
                    UploadDrafts[index] = draft;
                }
                else AddDraft(draft);
            }
        }
        finally
        {
            if (ReferenceEquals(_batchRead, read)) _batchRead = null;
            OnPropertyChanged(nameof(ShowUploadBatch));
            if (generation == _selectionGeneration) Busy = IsPreparingFile = false;
            ValidateDrafts();
        }
    }

    private void AddDraft(ServerEmojiUploadDraft draft)
    {
        draft.PropertyChanged += OnDraftChanged;
        UploadDrafts.Add(draft);
    }

    private static bool MatchesUploadAttempt(UploadServerEmojiRequest? attempt, string name, byte[] bytes) =>
        attempt is not null && string.Equals(attempt.Name, name, StringComparison.Ordinal) &&
        attempt.Content.AsSpan().SequenceEqual(bytes);

    private static UploadServerEmojiRequest GetUploadAttempt(UploadServerEmojiRequest? attempt, string name, byte[] bytes) =>
        MatchesUploadAttempt(attempt, name, bytes) ? attempt! : new UploadServerEmojiRequest(Guid.NewGuid(), name, bytes);

    private bool UploadNameTaken(string name, ServerEmojiImageSelection image, UploadServerEmojiRequest? attempt)
    {
        var owner = FindActiveByName(name);
        // A lost response may have left our own request in the catalog. Retrying it must remain safe.
        return owner is not null && (attempt?.RequestId != owner.Id ||
            !string.Equals(owner.Name, name, StringComparison.Ordinal) ||
            !MatchesUploadAttempt(attempt, name, image.Content.Bytes));
    }

    private void OnDraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ServerEmojiUploadDraft.Name)) return;
        if (sender is ServerEmojiUploadDraft draft) draft.OperationError = null;
        ValidateDrafts();
    }

    private void ValidateDrafts()
    {
        var names = UploadDrafts.Where(item => item.HasImage)
            .GroupBy(item => item.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var draft in UploadDrafts)
        {
            if (draft.Uploaded || draft.Image is not { } image) continue;
            var valid = ServerEmojiNamePolicy.IsValid(draft.Name);
            var conflict = valid && (names[draft.Name] > 1 || UploadNameTaken(draft.Name, image, draft.Attempt));
            draft.CanUpload = valid && !conflict;
            draft.SetError(!valid ? TextValue.Resource("ServerEmojiNameHelp") :
                conflict ? TextValue.Resource("ServerEmojiNameConflict") : draft.OperationError);
        }
        OnPropertyChanged(nameof(HasUploadDrafts));
        OnPropertyChanged(nameof(ShowUploadBatch));
        OnPropertyChanged(nameof(HasAnyUploadDraft));
        OnPropertyChanged(nameof(CanUploadBatch));
        OnPropertyChanged(nameof(BatchProgress));
        OnPropertyChanged(nameof(BatchActionText));
        UploadBatchCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void RemoveUploadDraft(ServerEmojiUploadDraft? draft)
    {
        if (!CanEditCatalog || draft is null || !UploadDrafts.Remove(draft)) return;
        draft.PropertyChanged -= OnDraftChanged;
        ValidateDrafts();
    }

    [RelayCommand]
    private void CancelUploadBatch()
    {
        if (!Busy || IsPreparingFile) ClearBatchDrafts();
    }

    private void ClearBatchDrafts()
    {
        _selectionGeneration++;
        _batchRead?.Cancel();
        _batchRead = null;
        _batchTotal = _batchProcessed = 0;
        foreach (var draft in UploadDrafts) draft.PropertyChanged -= OnDraftChanged;
        UploadDrafts.Clear();
        ValidateDrafts();
        if (IsPreparingFile) Busy = IsPreparingFile = false;
    }

    [RelayCommand(CanExecute = nameof(CanUploadBatch))]
    private async Task UploadBatchAsync()
    {
        if (!CanUploadBatch) return;
        var generation = _selectionGeneration;
        var ownerGeneration = _ownerGeneration;
        var drafts = UploadDrafts.Where(item => item.CanUpload && !item.Uploaded).ToArray();
        _batchTotal = drafts.Length;
        _batchProcessed = 0;
        OnPropertyChanged(nameof(BatchProgress));
        Busy = true;
        try
        {
            foreach (var draft in drafts)
            {
                if (_disposed || !CanManage || ownerGeneration != _ownerGeneration || generation != _selectionGeneration) return;
                var bytes = draft.Image!.Content.Bytes;
                draft.Attempt = GetUploadAttempt(draft.Attempt, draft.Name, bytes);
                try
                {
                    var attempt = draft.Attempt;
                    var confirmed = await CallAsync((api, address, token, ct) => api.UploadServerEmojiAsync(address, token, attempt, ct),
                        _lifetime.Token);
                    if (_disposed || !CanManage || generation != _selectionGeneration) return;
                    UpdateConfirmedEmoji(confirmed);
                    draft.MarkUploaded();
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (_disposed || generation != _selectionGeneration) return;
                    draft.OperationError = FailureText(error, true);
                    draft.SetError(draft.OperationError);
                }
                _batchProcessed++;
                OnPropertyChanged(nameof(BatchProgress));
            }
            await RefreshAsync();
            if (_disposed || generation != _selectionGeneration) return;
            if (CatalogLoadError is not null) OnPropertyChanged(nameof(Available));
            var uploaded = UploadDrafts.Count(item => item.Uploaded);
            Status = TextValue.Resource(CatalogLoadError is null ? "ServerEmojiBatchAdded" : "ServerEmojiBatchRefreshFailed",
                uploaded, UploadDrafts.Count - uploaded);
            StatusIsError = CatalogLoadError is not null || UploadDrafts.Count != uploaded;
            foreach (var draft in UploadDrafts.Where(item => item.Uploaded).ToArray())
            {
                draft.PropertyChanged -= OnDraftChanged;
                UploadDrafts.Remove(draft);
            }
            ValidateDrafts();
        }
        finally
        {
            if (ownerGeneration == _ownerGeneration)
            {
                _batchTotal = _batchProcessed = 0;
                Busy = false;
                ValidateDrafts();
            }
        }
    }
}
