using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Applies forum attachment selections while their source channel and view are current.</summary>
public sealed partial class TextChatViewModel
{
    private object? _forumAttachmentPickerOwner;
    private CancellationToken _forumAttachmentPickerLifetime;
    private Func<CancellationToken, Task<IReadOnlyList<string>>>? _pickForumAttachmentPathsAsync;
    private long _forumAttachmentComposerGeneration;

    internal void AttachForumAttachmentPicker(object owner,
        Func<CancellationToken, Task<IReadOnlyList<string>>> pickPathsAsync,
        CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(pickPathsAsync);
        _forumAttachmentPickerOwner = owner;
        _forumAttachmentPickerLifetime = lifetime;
        _pickForumAttachmentPathsAsync = pickPathsAsync;
    }

    internal void DetachForumAttachmentPicker(object owner)
    {
        if (!ReferenceEquals(_forumAttachmentPickerOwner, owner)) return;
        _forumAttachmentPickerOwner = null;
        _forumAttachmentPickerLifetime = CancellationToken.None;
        _pickForumAttachmentPathsAsync = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PickForumFilesFromPickerAsync()
    {
        return _pickForumAttachmentPathsAsync is { } pickPathsAsync
            ? PickForumFilesAsync(pickPathsAsync, _forumAttachmentPickerLifetime)
            : Task.CompletedTask;
    }

    internal async Task SelectForumFilesFromDropAsync(IEnumerable<string> paths, Func<bool> isViewCurrent)
    {
        if (!CanAttachForumFiles || SelectedSummary is not { } forum || !isViewCurrent()) return;
        var navigation = _forumNavigation.Version;
        var composerGeneration = _forumAttachmentComposerGeneration;
        var settingsGeneration = _forumNavigation.EditorVersion;
        await SelectForumFilesCoreAsync(paths, IsCurrent);
        if (IsCurrent()) IsForumComposerOpen = true;

        return;

        bool IsCurrent() => composerGeneration == _forumAttachmentComposerGeneration &&
                            settingsGeneration == _forumNavigation.EditorVersion &&
                            IsCurrentForumAttachmentSelection(forum.Id, navigation) && isViewCurrent();
    }

    private async Task PickForumFilesAsync(
        Func<CancellationToken, Task<IReadOnlyList<string>>> pickPathsAsync, CancellationToken pickerLifetime)
    {
        if (_lifetimeToken.IsCancellationRequested || pickerLifetime.IsCancellationRequested ||
            !IsForumComposerOpen || !CanAttachForumFiles || SelectedSummary is not { } forum) return;
        var navigation = _forumNavigation.Version;
        var composerGeneration = _forumAttachmentComposerGeneration;
        try
        {
            var paths = await pickPathsAsync(pickerLifetime);
            if (IsCurrent())
                await SelectForumFilesCoreAsync(paths, IsCurrent);
        }
        catch (Exception)
        {
            if (IsCurrent()) ShowAttachmentError();
        }

        return;

        bool IsCurrent() => IsForumComposerOpen &&
                            _forumAttachmentComposerGeneration == composerGeneration &&
                            !pickerLifetime.IsCancellationRequested &&
                            IsCurrentForumAttachmentSelection(forum.Id, navigation);
    }

    private bool IsCurrentForumAttachmentSelection(Guid forumId, long navigation) =>
        !_lifetimeToken.IsCancellationRequested && CanAttachForumFiles &&
        SelectedSummary?.Id == forumId && navigation == _forumNavigation.Version;
}
