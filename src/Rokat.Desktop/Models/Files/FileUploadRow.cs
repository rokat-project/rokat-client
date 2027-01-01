using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Files;

/// <summary>Projects one retained source and upload state with separate pause, resume and cancellation controls.</summary>
public sealed partial class FileUploadRow(
    ViewModels.Files.CatalogUploadsViewModel owner, string sourcePath, DateTime modifiedUtc,
    FileTransferItem transfer, CatalogUploadPublication publication, bool requiresValidation = false) : ObservableObject
{
    private IDisposable? _dismissLifetime;
    private IDisposable? _errorLifetime;
    private bool _showingDetails = transfer.State != FileTransferState.Cancelled;

    public string SourcePath { get; } = sourcePath;
    public CatalogUploadPublication Publication { get; } = publication;
    public DateTime SourceModifiedUtc { get; } = modifiedUtc;
    internal CancellationTokenSource? Cancellation { get; set; }

    public FileTransferItem Transfer
    {
        get;
        internal set
        {
            if (field == value) return;
            var progressOnly = field with
            {
                TransferredBytes = value.TransferredBytes,
                AttemptTransferredBytes = value.AttemptTransferredBytes
            } == value &&
                               field.State == FileTransferState.Uploading;
            var showProgressChanged = (field.TransferredBytes < field.Size) != (value.TransferredBytes < value.Size);
            field = value;
            if (progressOnly)
            {
                OnPropertyChanged(nameof(Progress));
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(TransferStatus));
                if (showProgressChanged) OnPropertyChanged(nameof(ShowProgress));
            }
            else Refresh();
        }
    } = transfer;

    public Exception? Failure
    {
        get;
        internal set
        {
            if (ReferenceEquals(value, field)) return;
            field = value;
            _errorLifetime?.Dispose();
            if (value is not null)
            {
                ErrorEventKey = new object();
                IsErrorVisible = true;
                _errorLifetime = StatusLifetime.Track(ErrorEventKey, () =>
                {
                    IsErrorVisible = false;
                    OnPropertyChanged(nameof(IsErrorVisible));
                    OnPropertyChanged(nameof(ShowLocalErrorNotice));
                    if (IsRejected) owner.RemoveRejected(this);
                }, isError: true);
            }
            else
            {
                _errorLifetime = null;
                IsErrorVisible = false;
            }
            Refresh();
        }
    }

    public bool IsRunning
    {
        get;
        internal set
        {
            field = value;
            Refresh();
        }
    }

    internal enum PublicationStage { NeedsValidation, Validating, Ready, Publishing, Published }
    internal PublicationStage PublicationState { get; set; } =
        requiresValidation ? PublicationStage.NeedsValidation : PublicationStage.Ready;
    public bool RequiresValidation => PublicationState is PublicationStage.NeedsValidation or PublicationStage.Validating;
    internal bool RequiresExplicitResume { get; set; }
    internal bool IsWaitingInBatch { get; set; }
    public bool CanPause => IsRunning || IsWaitingInBatch;
    internal bool IsRestored { get; set; }
    public bool IsValidating => PublicationState == PublicationStage.Validating;
    public bool IsPublishing => PublicationState == PublicationStage.Publishing;
    public bool IsPublished => PublicationState == PublicationStage.Published;
    internal bool CanBeginPublication => PublicationState is PublicationStage.NeedsValidation or PublicationStage.Ready;
    internal bool CanAutoValidate => PublicationState == PublicationStage.NeedsValidation && !RequiresExplicitResume;
    public bool IsRejected { get; private set; }
    public bool IsErrorVisible { get; private set; }
    internal bool UsesDesktopNotifications
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnPropertyChanged(nameof(ShowLocalResultNotice));
            OnPropertyChanged(nameof(ShowLocalErrorNotice));
        }
    }
    public bool ShowLocalResultNotice => !UsesDesktopNotifications && ShowResult;
    public bool ShowLocalErrorNotice => !UsesDesktopNotifications && IsErrorVisible;
    public object ErrorEventKey { get; private set; } = new();
    public object StatusEventKey { get; private set; } = new();
    internal bool HasResultNotification => _dismissLifetime is not null;
    public bool IsRemovalBlocked { get; private set; }
    public bool IsCancelled => Transfer.State == FileTransferState.Cancelled && Failure is null;
    public bool ShowResult => (IsPublished || IsCancelled) && !IsRemovalBlocked;
    public bool ShowTransferDetails => !ShowResult && !IsRejected;
    public bool ShowCompactFailure => ShowTransferDetails && Failure is not null;
    public bool ShowTransferControls => ShowTransferDetails && !ShowCompactFailure;
    public bool ShowProgress => IsRunning && !IsCancelling && Failure is null &&
                                Transfer.State == FileTransferState.Uploading &&
                                Transfer.TransferredBytes < Transfer.Size;
    public TextValue TransferStatus => Failure is null ? StateText : ErrorText;
    public bool IsCancelling { get; internal set; }
    internal bool IsActiveTransfer => !IsPublished && !IsCancelling && !RequiresExplicitResume && !IsCancelled &&
                                      Failure is null && (IsRunning || IsPublishing || IsValidating);
    public string Name => Transfer.FileName;

    public bool ShowResume => owner.CanUpload && !IsRunning && !IsWaitingInBatch && CanBeginPublication &&
                              !IsCancelling && FileTransferFailure.IsRetryable(Failure) &&
                              Transfer.State is FileTransferState.Completed or FileTransferState.Paused
                                  or FileTransferState.Failed or FileTransferState.Queued;

    public TextValue ResumeLabel => TextValue.Resource(Failure is not null ||
        Transfer.State == FileTransferState.Failed ? "UiRetry" : "UiResume");
    public TextValue CancelLabel => TextValue.Resource("Cancel");
    public TextValue DiscardLabel => TextValue.Resource("UiCatalogTransferRemove");

    internal void SetRejected(bool value)
    {
        if (IsRejected == value) return;
        IsRejected = value;
        Refresh();
    }

    public bool CanCancel => CancelCommand.CanExecute(null);
    public bool CanDiscard => DiscardCommand.CanExecute(null);
    public double Progress => Transfer.Progress * 100;

    public TextValue ErrorText => Transfer.State is FileTransferState.Completed or FileTransferState.Failed
        ? StateText
        : FileTransferErrorText.Describe(Failure) ?? TextValue.Resource("UiTheOperationFailedCheckTheConnectionAndFileAvailability");

    private enum Stage
    {
        Queued, Transferring, Checking, AwaitingVerification, Publishing, Published, Paused, Cancelled, Failed
    }

    // Byte transfer state is persisted separately from the current verification/publication step.
    private Stage CurrentStage => Transfer.State switch
    {
        FileTransferState.Queued when IsWaitingInBatch => Stage.Queued,
        FileTransferState.Completed when IsPublished => Stage.Published,
        FileTransferState.Completed when RequiresExplicitResume => Stage.Paused,
        FileTransferState.Completed when IsValidating => Stage.Checking,
        FileTransferState.Completed when IsPublishing => Stage.Publishing,
        FileTransferState.Completed when RequiresValidation => Stage.AwaitingVerification,
        FileTransferState.Completed => Stage.Publishing,
        FileTransferState.Paused => Stage.Paused,
        FileTransferState.Cancelled => Stage.Cancelled,
        FileTransferState.Failed => Stage.Failed,
        FileTransferState.Uploading when Transfer.TransferredBytes == Transfer.Size => Stage.Checking,
        _ => Stage.Transferring
    };

    public TextValue StateText => CurrentStage switch
    {
        Stage.Queued => TextValue.Resource("OutgoingQueued"),
        Stage.Published => TextValue.Resource("UiCatalogUploadPublished"),
        Stage.Paused => TextValue.Resource("UiPaused"),
        Stage.Checking => TextValue.Resource("UiCheckingUploadedFile"),
        Stage.Publishing => Failure is null || IsPublishing
            ? TextValue.Resource("UiCatalogUploadPublishing")
            : FileTransferErrorText.Describe(Failure) ?? TextValue.Resource("UiCouldNotPublishFile"),
        Stage.AwaitingVerification => Failure is AppApiException
        {
            ServerCode: ApiErrorCodes.FileNotFound or ApiErrorCodes.FileSourceUnavailable
                or ApiErrorCodes.FileUploadExpired
        }
            ? TextValue.Resource("UiUploadedFileUnavailable")
            : FileTransferErrorText.Describe(Failure) ?? TextValue.Resource(Failure is null
                ? "UiUploadNeedsVerification" : "UiCouldNotVerifyUploadedFile"),
        Stage.Cancelled => TextValue.Resource("UiCancelled"),
        Stage.Failed => FileTransferErrorText.Describe(Failure) ??
                        TextValue.Resource("UiFailedCheckTheConnectionAndFile"),
        _ when Transfer.Size < 1024 => $"{Transfer.TransferredBytes} / {Transfer.Size} B",
        _ => $"{Transfer.TransferredBytes / 1024d:0} / {Transfer.Size / 1024d:0} KiB"
    };

    [RelayCommand(CanExecute = nameof(CanExecuteResume))]
    private Task ResumeAsync()
    {
        return owner.ResumeAsync(this);
    }

    private bool CanExecuteResume()
    {
        return ShowResume;
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause()
    {
        owner.Pause(this);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteCancel))]
    private Task CancelAsync()
    {
        return owner.CancelAsync(this);
    }

    private bool CanExecuteCancel()
    {
        return owner.CanUpload && !IsCancelling && !owner.IsLocalOnly(this) &&
               Transfer.State is not (FileTransferState.Completed or FileTransferState.Cancelled);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDiscard))]
    private void Discard()
    {
        owner.Discard(this);
    }

    private bool CanExecuteDiscard()
    {
        return !IsRunning && !IsPublishing && !IsCancelling &&
               (Transfer.State is FileTransferState.Completed or FileTransferState.Cancelled || owner.IsLocalOnly(this));
    }

    internal void ScheduleDismiss()
    {
        StopDismissTimer();
        StatusEventKey = new object();
        _dismissLifetime = StatusLifetime.Track(StatusEventKey, () => owner.Discard(this),
            category: StatusCategory.Ordinary);
        OnPropertyChanged(nameof(StatusEventKey));
    }

    internal void SetRemovalBlocked(bool value)
    {
        if (IsRemovalBlocked == value) return;
        IsRemovalBlocked = value;
        UpdateVisibility();
        OnPropertyChanged(nameof(IsRemovalBlocked));
        OnPropertyChanged(nameof(ShowResult));
        OnPropertyChanged(nameof(ShowLocalResultNotice));
        OnPropertyChanged(nameof(ShowTransferDetails));
        OnPropertyChanged(nameof(ShowTransferControls));
        OnPropertyChanged(nameof(ShowCompactFailure));
    }

    internal void StopDismissTimer()
    {
        _dismissLifetime?.Dispose();
        _dismissLifetime = null;
        _errorLifetime?.Dispose();
        _errorLifetime = null;
    }

    private void UpdateVisibility()
    {
        // Progress changes frequently. Recount only when a row becomes a result or vice versa.
        if (_showingDetails == ShowTransferDetails) return;
        _showingDetails = ShowTransferDetails;
        owner.RefreshRowCount();
    }

    internal void Refresh()
    {
        UpdateVisibility();
        OnPropertyChanged(string.Empty);
        ResumeCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
    }
}
