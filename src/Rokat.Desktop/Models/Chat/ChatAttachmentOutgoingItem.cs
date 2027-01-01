using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents one submitted message's upload progress, cancellation and resumable retry without occupying the composer.</summary>
public sealed partial class ChatAttachmentOutgoingItem : ObservableObject
{
    private readonly CancellationToken _lifetime;

    public ChatAttachmentOutgoingItem(TextAttachmentSend submission, CancellationToken lifetime)
    {
        Submission = submission;
        _lifetime = lifetime;
        submission.Changed += OnChanged;
    }

    public TextAttachmentSend Submission { get; }
    internal event Action? StateChanged;
    public string Content => Submission.Content;
    public string FilesText => string.Join(", ", Submission.Files.Select(file => file.FileName));
    public double Progress => Submission.Progress;

    public bool IsVisible =>
        Submission.State is not (TextAttachmentSendState.Sent or TextAttachmentSendState.Cancelled);

    public bool IsFailed => Submission.State == TextAttachmentSendState.Failed;
    public bool CanRetry => IsFailed && FileTransferFailure.IsRetryable(Submission.Failure);
    public bool CanCancel => Submission.CanCancel;

    public TextValue StateText => Submission.State switch
    {
        TextAttachmentSendState.Failed when FileTransferErrorText.Describe(Submission.Failure) is { } text => text,
        TextAttachmentSendState.Failed when Submission.Failure is InvalidDataException => TextValue.Resource(
            "UiFileChangedOrUnavailableCancelAndSelectAgain"),
        TextAttachmentSendState.Failed => TextValue.Resource("OutgoingFailed"),
        TextAttachmentSendState.Publishing => TextValue.Resource("OutgoingSending"),
        _ => TextValue.Resource("UiUploadingFiles", Progress)
    };

    [RelayCommand(CanExecute = nameof(CanExecuteRetry))]
    private Task RetryAsync()
    {
        return StartAsync();
    }

    private bool CanExecuteRetry()
    {
        return CanRetry && !_lifetime.IsCancellationRequested;
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelAsync()
    {
        return Submission.CancelAsync();
    }

    public Task StartAsync()
    {
        return Submission.SendAsync(_lifetime);
    }

    private void OnChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested) return;
            Refresh();
            StateChanged?.Invoke();
        });
    }

    internal void Refresh()
    {
        OnPropertyChanged(string.Empty);
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    internal async Task StopAsync()
    {
        Submission.Changed -= OnChanged;
        await Submission.WaitAsync().ConfigureAwait(false);
    }
}
