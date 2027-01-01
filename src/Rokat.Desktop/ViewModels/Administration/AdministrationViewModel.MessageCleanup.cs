using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Confirms one-off removal of old messages independently of automatic data retention drafts.</summary>
public sealed partial class AdministrationViewModel
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestMessageCleanupCommand))]
    public partial decimal? MessageCleanupDays { get; set; } = 365;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMessageCleanupConfirmationVisible))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmMessageCleanupCommand))]
    public partial int? PendingMessageCleanupDays { get; private set; }

    public bool IsMessageCleanupConfirmationVisible => PendingMessageCleanupDays.HasValue;

    private bool CanRequestMessageCleanup => CanEdit && SelectedSection is { Id: "dataRetention" } &&
                                             Client.CanOpenSection("dataRetention") &&
                                             MessageCleanupDays is <= 36500 and var days &&
                                             IsWholeNumber(days, 1);

    private bool CanConfirmMessageCleanup => CanRequestMessageCleanup && PendingMessageCleanupDays.HasValue;

    [RelayCommand(CanExecute = nameof(CanRequestMessageCleanup))]
    private void RequestMessageCleanup()
    {
        if (CanRequestMessageCleanup) PendingMessageCleanupDays = checked((int)MessageCleanupDays!.Value);
    }

    private void CancelMessageCleanup()
    {
        PendingMessageCleanupDays = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmMessageCleanup))]
    private Task ConfirmMessageCleanupAsync()
    {
        if (!CanConfirmMessageCleanup || PendingMessageCleanupDays is not { } days) return Task.CompletedTask;
        CancelMessageCleanup();
        return RunAsync(async () =>
        {
            var result = await Client.ExecuteAsync((api, address, token, ct) =>
                    api.ClearOldMessagesAsync(address, token, new MessageCleanupRequest(Guid.NewGuid(), days), ct),
                _lifetime.Token);
            if (_loadedSections.Contains("fileLimits") && Client.CanOpenSection("fileLimits"))
                await LoadFilesAsync(true);
            Status = TextValue.Resource("AdminMessageCleanupCompleted", result.DeletedMessages,
                result.DeletedAttachments);
        });
    }
}
