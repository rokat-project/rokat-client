using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

public enum ServerLeaveAction
{
    Disconnect,
    Hide,
    DeleteProfile
}

/// <summary>Requires explicit confirmation for user-initiated server departure and preserves the originally selected target.</summary>
public sealed partial class MainWindowViewModel
{
    private Func<ServerContextEntry, ServerLeaveAction, CancellationToken, Task<bool>>? _serverLeaveConfirmation;
    private bool _isServerLeaveConfirmationOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerProfileDeletionError))]
    public partial TextValue? ServerProfileDeletionError { get; private set; }

    public bool HasServerProfileDeletionError => ServerProfileDeletionError is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerProfileDeletionSuccess))]
    public partial TextValue? ServerProfileDeletionSuccess { get; private set; }

    public bool HasServerProfileDeletionSuccess => ServerProfileDeletionSuccess is not null;

    public void SetServerLeaveConfirmation(
        Func<ServerContextEntry, ServerLeaveAction, CancellationToken, Task<bool>>? confirmation)
    {
        _serverLeaveConfirmation = confirmation;
    }

    internal bool HasServerProfileToDelete(ServerContextEntry? entry) =>
        entry is not null && Contexts.Contains(entry) && CanApplyServerLeave(entry, ServerLeaveAction.DeleteProfile);

    private bool CanDeleteServerProfile(ServerContextEntry? entry) => !IsBusy && HasServerProfileToDelete(entry);

    [RelayCommand(CanExecute = nameof(CanDeleteServerProfile))]
    private Task DeleteServerProfileAsync(ServerContextEntry? entry) =>
        entry is null ? Task.CompletedTask : RequestServerLeaveAsync(ServerLeaveAction.DeleteProfile, entry);

    private async Task RequestServerLeaveAsync(ServerLeaveAction action, ServerContextEntry? target = null)
    {
        var entry = target ?? ActiveContext;
        if (_serverLeaveConfirmation is not { } confirm || _isServerLeaveConfirmationOpen || IsBusy ||
            entry is null || !Contexts.Contains(entry) || !CanApplyServerLeave(entry, action)) return;

        var userId = entry.UserId;
        var token = _lifetime.Token;
        _isServerLeaveConfirmationOpen = true;
        try
        {
            if (!await confirm(entry, action, token).ConfigureAwait(true) || token.IsCancellationRequested ||
                !ReferenceEquals(confirm, _serverLeaveConfirmation) || IsBusy || !Contexts.Contains(entry) ||
                !CanApplyServerLeave(entry, action) ||
                (action == ServerLeaveAction.DeleteProfile && entry.UserId != userId)) return;

            var chat = ChatFor(entry.Context);
            if (chat is not null) await chat.WaitForPendingEditsAsync();
            bool Current() => !token.IsCancellationRequested && !IsBusy && Contexts.Contains(entry) &&
                userId == entry.UserId && ReferenceEquals(chat, ChatFor(entry.Context)) && CanApplyServerLeave(entry, action);
            if (!Current()) return;
            if (ReferenceEquals(entry, ActiveContext))
            {
                if (!await ConfirmWorkspaceExitAsync(() => Current() && ReferenceEquals(entry, ActiveContext),
                        chat?.ChangedEditors(), leavePersonalSettings: false)) return;
                LeaveAdministration();
            }
            else if (chat?.ChangedEditors() is { Count: > 0 } changes &&
                     (!await UnsavedChanges.ConfirmAsync(changes) || !Current())) return;

            await ChangeContextAsync(action, entry, userId).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ConfirmServerLeave");
            SetConnectionError("RequestFailed", mutateState: false);
        }
        finally
        {
            _isServerLeaveConfirmationOpen = false;
        }
    }

    private static bool CanApplyServerLeave(ServerContextEntry entry, ServerLeaveAction action) => action switch
    {
        ServerLeaveAction.Disconnect => entry.IsEnabled,
        ServerLeaveAction.DeleteProfile => !string.IsNullOrWhiteSpace(entry.Context.ProfileSecret),
        _ => true
    };
}
