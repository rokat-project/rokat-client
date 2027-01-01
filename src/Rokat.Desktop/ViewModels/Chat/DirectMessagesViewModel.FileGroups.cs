using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Projects one live invitation into stable rows so progress never resets consent, focus or scrolling.</summary>
public sealed partial class DirectMessagesViewModel
{
    [ObservableProperty]
    public partial IReadOnlyList<DirectFileRow> TransferFiles { get; private set; } = [];

    public bool ShowGroupTransfer => IsTransferPending && ActiveTransfer is { Files.Count: > 0 };
    public bool ShowTransferStatus => HasTransfer && !ShowGroupTransfer;
    public bool IsDirectTransferRunning => ActiveTransfer?.State == DirectFileState.Transferring;
    public bool CanAcceptFiles => IsFileOffered && (TransferFiles.Count == 0 || TransferFiles.Any(row => row.Selected));
    public bool IsAllSelected => TransferFiles.All(row => row.Selected);
    public TextValue SelectFilesLabel => TextValue.Resource(IsAllSelected ? "DirectFilesSelectNone" : "DirectFilesSelectAll");
    public TextValue AcceptFilesLabel => IsAllSelected ? TextValue.Resource("DirectFilesAcceptAll") :
        TextValue.Resource("DirectFilesAcceptCount", TransferFiles.Count(row => row.Selected));
    public TextValue RetryFileLabel => ActiveTransfer is { Files.Count: > 0 } transfer
        ? TextValue.Resource("DirectFilesRetryCount", RetryPaths(transfer).Count())
        : TextValue.Resource("DirectMessagesRetryFile");

    public TextValue GroupProgressText
    {
        get
        {
            if (ActiveTransfer is not { } transfer) return string.Empty;
            if (IsFileOffered)
            {
                var selected = TransferFiles.Where(row => row.Selected).ToArray();
                return TextValue.Resource("DirectFilesSelected", selected.Length, TransferFiles.Count,
                    AttachmentImageInfo.FormatSize(selected.Sum(row => row.Item.Size)));
            }
            if (!IsDirectTransferRunning) return AttachmentImageInfo.FormatSize(transfer.Size);
            return TextValue.Resource("UiCountOfTotal", AttachmentImageInfo.FormatSize(transfer.Bytes),
                AttachmentImageInfo.FormatSize(transfer.Size));
        }
    }

    public bool ShowSpeed => ActiveTransfer is { State: DirectFileState.Transferring, BytesPerSecond: > 0 } file &&
                             file.Bytes < file.Size;
    public TextValue GroupSpeedText
    {
        get
        {
            if (!ShowSpeed || ActiveTransfer is not { } file) return string.Empty;
            var remaining = (long)Math.Ceiling((file.Size - file.Bytes) / (double)file.BytesPerSecond);
            var time = remaining >= 3600 ? $"{remaining / 3600}:{remaining / 60 % 60:00}:{remaining % 60:00}" :
                $"{remaining / 60}:{remaining % 60:00}";
            return TextValue.Resource("DirectFilesSpeed", AttachmentImageInfo.FormatSize(file.BytesPerSecond), time);
        }
    }

    private static TextValue GroupLabel(DirectFileOverview transfer)
    {
        var count = transfer.Files.Count;
        var done = transfer.Files.Count(file => file.State == DirectFileState.Completed);
        if (transfer.State == DirectFileState.Completed && done == 0) return TextValue.Resource("DirectFilesAllSkipped");
        if (transfer.State == DirectFileState.Completed)
            return TextValue.Resource("DirectFilesCompleted", done, count);
        if (!IsPending(transfer.State) && done == 0) return TextValue.Resource($"DirectFiles_{transfer.State}");
        if (!IsPending(transfer.State))
            return TextValue.Join(" · ", TextValue.Resource($"DirectFiles_{transfer.State}"),
                TextValue.Resource("DirectFilesCompleted", done, count));
        return TextValue.Resource($"DirectFiles_{transfer.State}", count, done);
    }

    private int[] SelectedFileIndices() => TransferFiles.Count == 0 ? [0] :
        TransferFiles.Where(row => row.Selected).Select(row => row.Index).ToArray();

    partial void OnActiveTransferChanged(DirectFileOverview? oldValue, DirectFileOverview? newValue)
    {
        if (newValue is not { Files.Count: > 0 } transfer || !IsPending(transfer.State))
            TransferFiles = [];
        else if (oldValue?.Id != transfer.Id || TransferFiles.Count != transfer.Files.Count)
            TransferFiles = transfer.Files.Select((item, index) =>
                new DirectFileRow(index, item, SelectionChanged)).ToArray();
        else
            foreach (var row in TransferFiles) row.Item = transfer.Files[row.Index];

        if (oldValue?.Id != newValue?.Id || oldValue?.State != newValue?.State) SelectionChanged();
    }

    private bool _selectingFiles;
    private void SelectionChanged()
    {
        if (_selectingFiles) return;
        OnPropertyChanged(nameof(IsAllSelected));
        OnPropertyChanged(nameof(SelectFilesLabel));
        OnPropertyChanged(nameof(AcceptFilesLabel));
        OnPropertyChanged(nameof(CanAcceptFiles));
        OnPropertyChanged(nameof(GroupProgressText));
    }

    [RelayCommand]
    private void ToggleFileSelection()
    {
        if (!IsFileOffered) return;
        var selected = !IsAllSelected;
        _selectingFiles = true;
        try
        {
            foreach (var row in TransferFiles) row.Selected = selected;
        }
        finally { _selectingFiles = false; }
        SelectionChanged();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SkipFileAsync(DirectFileRow? row)
    {
        if (row is null || !row.CanSkip || !TransferFiles.Contains(row) || !IsDirectTransferRunning ||
            ActiveTransfer is not { } transfer || Selected?.Key != transfer.Conversation) return;
        await RunAsync(() => _service.SkipFileAsync(transfer.Conversation, transfer.Id, row.Index, _lifetime), false);
    }

    internal static IEnumerable<string> RetryPaths(DirectFileOverview transfer)
    {
        if (transfer.Incoming || IsPending(transfer.State) || transfer.State == DirectFileState.Completed) yield break;
        if (transfer.Files.Count == 0 && transfer.SourcePath is { } path) yield return path;
        foreach (var file in transfer.Files)
            if (file.SourcePath is { } source && !file.SkipRequested &&
                (IsFailure(file.State) || file.State == DirectFileState.Cancelled))
                yield return source;
    }
}

/// <summary>Represents an item in one incoming selection or sequential transfer.</summary>
public sealed partial class DirectFileRow : ObservableObject
{
    private readonly Action _changed;
    internal DirectFileRow(int index, DirectFileItemOverview item, Action changed)
    {
        Index = index;
        Item = item;
        _changed = changed;
    }

    public int Index { get; }
    [ObservableProperty] public partial bool Selected { get; set; } = true;
    partial void OnSelectedChanged(bool value) => _changed();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(Details), nameof(Transferring), nameof(CanSkip), nameof(Completed))]
    public partial DirectFileItemOverview Item { get; internal set; }
    public string Name => Item.Name;
    public bool Completed => Item.State == DirectFileState.Completed;
    public bool Transferring => Item.State == DirectFileState.Transferring;
    public bool CanSkip => !Item.SkipRequested && (Item.State == DirectFileState.Waiting ||
                           Transferring && Item.Bytes < Item.Size);
    public double Progress => Item.Size <= 0 ? 0 : 100d * Item.Bytes / Item.Size;
    public TextValue Details => Item.State switch
    {
        DirectFileState.Declined => TextValue.Resource("DirectFilesNotSelected"),
        DirectFileState.Cancelled => TextValue.Resource("DirectFilesSkipped"),
        _ when Item.SkipRequested => TextValue.Resource("DirectFilesSkipping"),
        _ when Transferring && Item.Size == Item.Bytes => TextValue.Resource("DirectFilesFinalizing"),
        _ when Transferring => TextValue.Resource("UiCountOfTotal", AttachmentImageInfo.FormatSize(Item.Bytes),
            AttachmentImageInfo.FormatSize(Item.Size)),
        _ => AttachmentImageInfo.FormatSize(Item.Size)
    };
}
