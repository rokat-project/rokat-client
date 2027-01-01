using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Stages local files until the sender explicitly chooses one or all of them.</summary>
public sealed partial class DirectMessagesViewModel
{
    private readonly DirectFileDraftStore _fileDraftStore;
    private bool _disposed;

    [NotifyPropertyChangedFor(nameof(ShowFileDrafts), nameof(HasMultipleDrafts), nameof(FileDraftSummary),
        nameof(OfferDraftsLabel), nameof(PendingDraftLabel))]
    [NotifyCanExecuteChangedFor(nameof(OfferAllDraftsCommand))]
    [ObservableProperty] public partial IReadOnlyList<DirectFileDraft> FileDrafts { get; private set; } = [];
    public bool CanOfferDraft => CanCompose && !IsBusy && !IsTransferPending;
    public bool HasMultipleDrafts => FileDrafts.Count > 1;
    public TextValue PendingDraftLabel => TextValue.Resource("DirectFilesInDraft", FileDrafts.Count);
    public TextValue OfferDraftsLabel => TextValue.Resource("DirectMessagesSendCount", FileDrafts.Count);
    public TextValue FileDraftSummary
    {
        get
        {
            var count = TextValue.Resource("DirectMessagesFileCount", FileDrafts.Count);
            if (FileDrafts.Any(file => file.Size is null)) return count;
            var size = FileDrafts.Sum(file => (decimal)file.Size.GetValueOrDefault());
            return size <= long.MaxValue
                ? TextValue.Join(" · ", count, AttachmentImageInfo.FormatSize((long)size))
                : count;
        }
    }

    internal void StageFiles(ChatClipboardContent content)
    {
        if (Selected is not { } selection || !CanCompose || !IsViewingConversation(selection.Key))
        {
            content.Image?.Dispose();
            return;
        }

        if (content.Paths.Count + FileDrafts.Count > DirectFileBatch.MaximumCount &&
            content.Paths.Concat(FileDrafts.Select(file => file.SourcePath))
                .Distinct(DirectFileDraftStore.PathComparer).Skip(DirectFileBatch.MaximumCount).Any())
        {
            content.Image?.Dispose();
            Error = string.Format(Strings.Culture, Strings.Get("DirectFilesDraftLimit"), DirectFileBatch.MaximumCount);
            return;
        }
        var files = _fileDraftStore.Stage(content);
        if (files.Count > 0) _ = ReadDraftSizesAsync(files);
    }

    [RelayCommand]
    private Task CheckFileDraftAsync(DirectFileDraft? file) =>
        file is not null && FileDrafts.Contains(file) ? ReadDraftSizesAsync([file]) : Task.CompletedTask;

    private async Task ReadDraftSizesAsync(IReadOnlyList<DirectFileDraft> files)
    {
        var sizes = await Task.Run(() => files.Select(file =>
        {
            try { return (long?)new FileInfo(file.SourcePath).Length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            { return null; }
        }).ToArray());
        if (_disposed || _lifetime.IsCancellationRequested) return;
        for (var index = 0; index < files.Count; index++)
        {
            files[index].Size = sizes[index];
            files[index].Unavailable = sizes[index] is null;
        }
        OnPropertyChanged(nameof(FileDraftSummary));
        OfferAllDraftsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void RemoveFileDraft(DirectFileDraft? file)
    {
        if (file is null || !FileDrafts.Contains(file)) return;
        _fileDraftStore.Remove(file);
    }

    [RelayCommand]
    private void RemoveAllFileDrafts()
    {
        if (Selected is not { } selection || FileDrafts.Count == 0) return;
        var files = FileDrafts;
        _fileDraftStore.TakeAll(selection.Key);
        foreach (var file in files) file.Image?.Dispose();
    }

    [RelayCommand]
    private Task OfferDraftAsync(DirectFileDraft? file) =>
        file is not null && FileDrafts.Contains(file) ? OfferDraftsAsync([file]) : Task.CompletedTask;

    private bool AllDraftsAvailable => FileDrafts.Count is > 0 and <= DirectFileBatch.MaximumCount &&
        FileDrafts.All(file => !file.Unavailable);

    [RelayCommand(CanExecute = nameof(AllDraftsAvailable))]
    private Task OfferAllDraftsAsync() => OfferDraftsAsync(FileDrafts);

    private async Task OfferDraftsAsync(IReadOnlyList<DirectFileDraft> files)
    {
        if (files.Count == 0 || files.Any(file => file.Unavailable) || !CanOfferDraft || Selected is not { } selection ||
            !IsViewingConversation(selection.Key)) return;
        // The operation owns temporary images until the original draft or the live transfer takes over.
        var state = _fileDraftStore.Capture(selection.Key);
        if (files.Count == 1) _fileDraftStore.Take(files[0]);
        else _fileDraftStore.TakeAll(selection.Key);
        var paths = files.Select(file => file.SourcePath).ToArray();
        var offered = await RunAsync(() => _service.OfferFilesAsync(selection.Key, paths, _lifetime));
        if (_disposed || _lifetime.IsCancellationRequested || !_fileDraftStore.IsCurrent(selection.Key, state))
        {
            foreach (var file in files) file.Image?.Dispose();
            return;
        }
        if (!offered)
        {
            _fileDraftStore.Restore(selection.Key, state, files);
            _ = ReadDraftSizesAsync(files);
            return;
        }
        _fileDraftStore.KeepOffer(selection.Key, files);
        var transfer = _service.Transfer(selection.Key);
        ApplyTransfer(selection.Key, transfer);
    }
}

/// <summary>Exposes a file name to the composer and keeps the local source private.</summary>
public sealed partial class DirectFileDraft : ObservableObject
{
    internal DirectFileDraft(string path, ClipboardImageFile? image)
    {
        SourcePath = path;
        Image = image;
    }

    internal string SourcePath { get; }
    internal ClipboardImageFile? Image { get; }
    public string Name => Path.GetFileName(SourcePath);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeLabel))]
    public partial long? Size { get; internal set; }
    [ObservableProperty] public partial bool Unavailable { get; internal set; }
    public string SizeLabel => Size is { } size ? AttachmentImageInfo.FormatSize(size) : string.Empty;
}
