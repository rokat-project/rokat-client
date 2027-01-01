using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Edits an emoji name while retaining its identity and safe retry request.</summary>
public sealed partial class ServerEmojiCatalogViewModel
{
    private ServerEmojiDto? _editingEmoji;
    private ServerEmojiDto? _latestRenameEmoji;
    private RenameServerEmojiRequest? _renameAttempt;
    private bool _renameNeedsRefresh;

    public bool IsRenaming => _editingEmoji is not null;
    public bool RenameNeedsRefresh => _renameNeedsRefresh;
    public bool RenameMissing => IsRenaming && !_renameNeedsRefresh && _latestRenameEmoji is null;
    public bool RenameNeedsReview => _editingEmoji is { } original && _latestRenameEmoji is { } latest &&
        (original.Version != latest.Version || original.Name != latest.Name);
    public string RenameCurrentName => _latestRenameEmoji?.Name ?? _editingEmoji?.Name ?? string.Empty;
    public string? RenameReactionKey => _editingEmoji?.ReactionKey;
    public bool CanAcceptRenameSnapshot => CanEditCatalog && RenameNeedsReview && !RenameNeedsRefresh;
    public bool CanSaveRename => CanEditCatalog && _editingEmoji is { } item &&
        ServerEmojiNamePolicy.IsValid(RenameName) && !string.Equals(item.Name, RenameName, StringComparison.Ordinal) &&
        !HasRenameConflict && !RenameNeedsRefresh && !RenameMissing && !RenameNeedsReview;
    public bool HasRenameConflict => _editingEmoji is { } item && Available.Any(other =>
        other.Id != item.Id && string.Equals(other.Name, RenameName, StringComparison.OrdinalIgnoreCase));
    public bool HasRenameError => IsRenaming && (!ServerEmojiNamePolicy.IsValid(RenameName) || HasRenameConflict ||
        RenameNeedsRefresh || RenameMissing || RenameNeedsReview);
    public TextValue RenameValidation => RenameNeedsRefresh ? TextValue.Resource("ServerEmojiRenameRefreshRequired") :
        RenameMissing ? TextValue.Resource("ServerEmojiRenameMissing") :
        RenameNeedsReview ? TextValue.Resource("ServerEmojiRenameChanged") :
        HasRenameConflict ? TextValue.Resource("ServerEmojiNameConflict") :
        TextValue.Resource("ServerEmojiNameHelp");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveRename), nameof(HasRenameConflict), nameof(HasRenameError), nameof(RenameValidation))]
    [NotifyCanExecuteChangedFor(nameof(SaveRenameCommand))]
    public partial string RenameName { get; set; } = string.Empty;

    [RelayCommand]
    private void BeginRename(ServerEmojiDto? emoji)
    {
        if (!CanEditCatalog || emoji is null || emoji.DeletedAt is not null) return;
        PendingDeletion = null;
        DismissStatus();
        _editingEmoji = emoji;
        _latestRenameEmoji = emoji;
        _renameNeedsRefresh = false;
        _renameAttempt = null;
        RenameName = emoji.Name;
        NotifyRenameState();
    }

    [RelayCommand]
    private void CancelRename()
    {
        if (!Busy) ClearRename();
    }

    private void ClearRename()
    {
        _editingEmoji = null;
        _latestRenameEmoji = null;
        _renameNeedsRefresh = false;
        _renameAttempt = null;
        RenameName = string.Empty;
        NotifyRenameState();
    }

    private void NotifyRenameState()
    {
        OnPropertyChanged(nameof(IsRenaming));
        OnPropertyChanged(nameof(CanSaveRename));
        OnPropertyChanged(nameof(HasRenameConflict));
        OnPropertyChanged(nameof(HasRenameError));
        OnPropertyChanged(nameof(RenameValidation));
        OnPropertyChanged(nameof(RenameNeedsRefresh));
        OnPropertyChanged(nameof(RenameMissing));
        OnPropertyChanged(nameof(RenameNeedsReview));
        OnPropertyChanged(nameof(RenameCurrentName));
        OnPropertyChanged(nameof(RenameReactionKey));
        OnPropertyChanged(nameof(CanAcceptRenameSnapshot));
        SaveRenameCommand.NotifyCanExecuteChanged();
    }

    private void ReconcileRename()
    {
        if (_editingEmoji is not { } original) return;
        _latestRenameEmoji = Available.FirstOrDefault(item => item.Id == original.Id);
        _renameNeedsRefresh = false;
        NotifyRenameState();
    }

    [RelayCommand]
    private void AcceptRenameSnapshot()
    {
        if (!CanAcceptRenameSnapshot || _latestRenameEmoji is not { } latest) return;
        _editingEmoji = latest;
        _renameAttempt = null;
        NotifyRenameState();
    }

    [RelayCommand(CanExecute = nameof(CanSaveRename))]
    private async Task SaveRenameAsync()
    {
        if (!CanSaveRename || _editingEmoji is not { } item) return;
        var ownerGeneration = _ownerGeneration;
        Busy = true;
        try
        {
            if (_renameAttempt is null || _renameAttempt.Name != RenameName || _renameAttempt.ExpectedVersion != item.Version)
                _renameAttempt = new RenameServerEmojiRequest(Guid.NewGuid(), RenameName, item.Version);
            var attempt = _renameAttempt;
            var updated = await CallAsync((api, address, token, ct) =>
                api.RenameServerEmojiAsync(address, token, item.Id, attempt, ct), _lifetime.Token);
            if (_disposed || !CanManage || ownerGeneration != _ownerGeneration || _editingEmoji?.Id != item.Id) return;
            UpdateConfirmedEmoji(updated);
            OnPropertyChanged(nameof(Available));
            ValidateDrafts();
            ClearRename();
            await RefreshAsync();
            if (_disposed || ownerGeneration != _ownerGeneration || !CanManage) return;
            Status = TextValue.Resource(CatalogLoadError is null ? "ServerEmojiRenamed" : "ServerEmojiRenamedRefreshFailed", updated.Name);
            StatusIsError = CatalogLoadError is not null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AppApiException error) when (error.ServerCode == ApiErrorCodes.Conflict)
        {
            if (_disposed || !CanManage || ownerGeneration != _ownerGeneration || _editingEmoji?.Id != item.Id) return;
            // A confirmed conflict did not apply this request. Refresh once before another attempt.
            _renameAttempt = null;
            _renameNeedsRefresh = true;
            NotifyRenameState();
            await RefreshAsync();
            if (CanManage && ownerGeneration == _ownerGeneration && _editingEmoji?.Id == item.Id &&
                CatalogLoadError is null && !HasRenameError)
            {
                Status = TextValue.Resource("ServerEmojiCatalogChanged");
                StatusIsError = true;
            }
        }
        catch (Exception error)
        {
            if (CanManage && ownerGeneration == _ownerGeneration && _editingEmoji?.Id == item.Id)
                ShowFailure(error);
        }
        finally
        {
            if (ownerGeneration == _ownerGeneration) Busy = false;
        }
    }
}
