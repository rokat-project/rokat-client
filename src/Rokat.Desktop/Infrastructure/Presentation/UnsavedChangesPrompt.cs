using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Names an affected editor and optionally provides a route back to it.</summary>
public sealed record ChangedSection(TextValue Name, Action? Open = null)
{
    public bool CanOpen => Open is not null;
}

/// <summary>Combines editor and workspace changes when a destination is ready to open.</summary>
internal delegate Task<bool> ConfirmNavigation(IReadOnlyList<ChangedSection> changes, Func<bool> isCurrent);

/// <summary>Serializes requests to discard edits. A second navigation cannot replace the pending destination.</summary>
public sealed partial class UnsavedChangesPrompt : ObservableObject
{
    private Action<bool>? _complete;
    private object? _owner;

    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<ChangedSection> Sections { get; private set; } = [];

    /// <summary>Lets the owning editor reconcile a submitted change before deciding what could be lost.</summary>
    internal static Task WaitForSavesAsync(params IAsyncRelayCommand?[] commands) =>
        Task.WhenAll(commands.Select(command => command?.ExecutionTask).OfType<Task>().Where(task => !task.IsCompleted));

    /// <summary>Recheck the live editors because another section can start saving while the first one finishes.</summary>
    internal static async Task WaitUntilIdleAsync(Func<Task> pendingSaves)
    {
        while (pendingSaves() is { IsCompletedSuccessfully: false } pending)
            await pending;
    }

    internal void RequestClose(TextValue? changedSection, object owner, Action close)
    {
        if (IsOpen) return;
        if (changedSection is null) close();
        else Request([new ChangedSection(changedSection)], close, owner);
    }

    internal void Request(IReadOnlyList<ChangedSection> sections, Action discard, object? owner = null)
    {
        if (IsOpen) return;
        Show(sections, owner, accepted =>
        {
            if (accepted) discard();
        });
    }

    internal Task<bool> ConfirmAsync(TextValue name, object owner) => ConfirmAsync([new ChangedSection(name)], owner);

    internal Task<bool> ConfirmAsync(IReadOnlyList<ChangedSection> sections, object? owner = null)
    {
        if (IsOpen) return Task.FromResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Show(sections, owner, accepted => completion.TrySetResult(accepted));
        return completion.Task;
    }

    internal void CancelFor(object owner)
    {
        if (ReferenceEquals(_owner, owner)) Cancel();
    }

    private void Show(IReadOnlyList<ChangedSection> sections, object? owner, Action<bool> complete)
    {
        _owner = owner;
        _complete = complete;
        Sections = sections;
        IsOpen = true;
    }

    [RelayCommand]
    public void Confirm() => Finish(true);

    [RelayCommand]
    public void Cancel() => Finish(false);

    [RelayCommand]
    private void ReturnToSection(ChangedSection? section)
    {
        if (section?.Open is not { } open || !Sections.Contains(section)) return;
        Cancel();
        open();
    }

    private void Finish(bool accepted)
    {
        if (_complete is not { } complete) return;
        _complete = null;
        _owner = null;
        IsOpen = false;
        Sections = [];
        complete(accepted);
    }
}
