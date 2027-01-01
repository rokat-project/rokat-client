using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Files;

/// <summary>Presents download progress, its saved result and the same retry and cancel actions as outgoing attachments.</summary>
public sealed partial class FileDownloadItem : ObservableObject
{
    private readonly CancellationToken _lifetime;
    private readonly CancellationToken _request;
    private IDisposable? _dismissalLifetime;
    private IDisposable? _errorLifetime;
    private volatile bool _detached;
    private FileDownloadState _lastState;

    public FileDownloadItem(FileDownloadOperation operation, Guid? channelId, CancellationToken lifetime,
        CancellationToken request)
    {
        Operation = operation;
        ChannelId = channelId;
        _lifetime = lifetime;
        _request = request;
        _lastState = operation.State;
        IsErrorVisible = operation.State == FileDownloadState.Failed;
        operation.Changed += OnChanged;
    }

    public FileDownloadOperation Operation { get; }
    internal CatalogFileDto? CatalogFile { get; init; }
    internal (Guid ResultId, FileAttachmentDto Attachment)? BotSource { get; init; }
    public Guid? ChannelId { get; }
    public string FileName => Operation.FileName;
    public double Progress => Operation.Progress;
    public bool IsCompleted => Operation.State == FileDownloadState.Completed;
    public bool IsFailed => Operation.State == FileDownloadState.Failed;
    public bool IsActive => !IsCompleted && !IsFailed;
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
    public bool ShowLocalResultNotice => !UsesDesktopNotifications && IsCompleted;
    public bool ShowLocalErrorNotice => !UsesDesktopNotifications && IsErrorVisible;
    public object StatusEventKey { get; private set; } = new();

    public bool CanRetry => Operation.State == FileDownloadState.Failed &&
                            (Operation.Failure is InvalidDataException ||
                             FileTransferFailure.IsRetryable(Operation.Failure));

    public TextValue StateText => Operation.State switch
    {
        FileDownloadState.Completed => TextValue.Resource("UiSavedToDownloadsTransferText007"),
        FileDownloadState.Failed when Operation.Failure is UnauthorizedAccessException => TextValue.Resource(
            "UiTheDownloadsFolderIsInaccessibleCheckFileSavePermissions"),
        FileDownloadState.Failed => FileTransferErrorText.Describe(Operation.Failure) ??
                                    TextValue.Resource("UiDownloadFailedRetryAvailable"),
        _ => TextValue.Resource("UiDownloading", Progress)
    };

    public TextValue DetailsText => IsCompleted ? Operation.SavedPath ?? StateText
        : Operation.Size < 1024 ? TextValue.Raw("{0} / {1} B · {2}", Operation.ReceivedBytes, Operation.Size, StateText)
        : Operation.Size < 1_048_576 ? TextValue.Raw("{0:0.#} / {1:0.#} KiB · {2}", Operation.ReceivedBytes / 1024d,
            Operation.Size / 1024d, StateText)
        : TextValue.Raw("{0:0.#} / {1:0.#} MiB · {2}", Operation.ReceivedBytes / 1_048_576d,
            Operation.Size / 1_048_576d, StateText);

    public TextValue RetryLabel => TextValue.Resource("UiRetry");
    public TextValue CancelLabel => TextValue.Resource("Cancel");
    public TextValue DismissLabel => TextValue.Resource("UiDismissCompletedDownload");

    [RelayCommand(CanExecute = nameof(CanExecuteRetry))]
    private Task RetryAsync()
    {
        return StartAsync();
    }

    private bool CanExecuteRetry()
    {
        return CanRetry && !_lifetime.IsCancellationRequested && !_request.IsCancellationRequested;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteCancel))]
    private Task CancelAsync()
    {
        return Operation.CancelAsync();
    }

    private bool CanExecuteCancel()
    {
        return !IsCompleted;
    }

    [RelayCommand(CanExecute = nameof(IsCompleted))]
    private void Dismiss()
    {
        Dismissed?.Invoke(this);
    }

    private void DismissError()
    {
        if (_detached || _lifetime.IsCancellationRequested || !IsFailed) return;
        IsErrorVisible = false;
        OnPropertyChanged(nameof(IsErrorVisible));
        OnPropertyChanged(nameof(ShowLocalErrorNotice));
        if (!CanRetry) Dismissed?.Invoke(this);
    }

    internal event Action? StateChanged;
    internal event Action<FileDownloadItem>? Dismissed;

    public Task StartAsync()
    {
        ResetFailedAttempt();
        return Operation.StartAsync(_lifetime, _request);
    }

    private void ResetFailedAttempt()
    {
        if (!IsFailed) return;

        // StartAsync raises Changed synchronously, but the dispatcher may observe only the
        // final failure of a very quick retry. Force a new event boundary before starting it.
        _lastState = FileDownloadState.Queued;
        _errorLifetime?.Dispose();
        _errorLifetime = null;
        IsErrorVisible = false;
    }

    private void OnChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested || _detached) return;
            var previous = _lastState;
            Refresh();
            if (_lastState != previous) StateChanged?.Invoke();
        });
    }

    private void Refresh()
    {
        var state = Operation.State;
        if (state == FileDownloadState.Failed && _lastState != FileDownloadState.Failed)
        {
            StatusEventKey = new object();
            IsErrorVisible = true;
            _errorLifetime?.Dispose();
            _errorLifetime = StatusLifetime.Track(StatusEventKey, DismissError, isError: true);
        }
        else if (state != FileDownloadState.Failed && _lastState == FileDownloadState.Failed)
        {
            _errorLifetime?.Dispose();
            _errorLifetime = null;
            IsErrorVisible = false;
        }
        _lastState = state;
        if (IsCompleted) TrackCompletionLifetime();
        OnPropertyChanged(string.Empty);
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
    }

    internal void Detach()
    {
        _detached = true;
        _dismissalLifetime?.Dispose();
        _dismissalLifetime = null;
        _errorLifetime?.Dispose();
        _errorLifetime = null;
        Operation.Changed -= OnChanged;
    }

    private void TrackCompletionLifetime()
    {
        if (_detached || !IsCompleted || _dismissalLifetime is not null) return;
        _dismissalLifetime = StatusLifetime.Track(this, () =>
        {
            if (!_detached && !_lifetime.IsCancellationRequested && IsCompleted) Dismissed?.Invoke(this);
        }, category: StatusCategory.Ordinary);
    }
}
