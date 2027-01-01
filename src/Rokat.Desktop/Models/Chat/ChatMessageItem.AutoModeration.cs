using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Offers a permission-scoped route from a system alert to its server-filtered journal record.</summary>
public sealed partial class ChatMessageItem
{
    public bool CanAddAutoModWord => !IsTransientBot && !IsDeleted && !IsOutgoing &&
                                     !string.IsNullOrWhiteSpace(Message.Content) &&
                                     _chatFeatureOwner?.CanAddAutoModWord == true;

    public bool HasAutoModLink => !IsDeleted && Message.AutoModEventId.HasValue &&
                                  _chatFeatureOwner?.CanViewAutoModJournal == true;
    public bool IsAutoModActionElevated =>
        _chatFeatureOwner?.IsServerPermissionElevated(ChannelPermission.ManageAutoMod | ChannelPermission.OpenAdminPanel) ?? true;

    internal void RefreshPermissionHighlights()
    {
        OnPropertyChanged(nameof(IsModeratorDeleteActionElevated));
        OnPropertyChanged(nameof(IsPinActionElevated));
        OnPropertyChanged(nameof(IsAutoModActionElevated));
    }

    [RelayCommand]
    private void OpenAutoModEvent()
    {
        if (HasAutoModLink && Message.AutoModEventId is { } id) _chatFeatureOwner?.OpenAutoModEvent(id);
    }

    [RelayCommand]
    private void AddAutoModWord(string? selectedText)
    {
        if (CanAddAutoModWord)
            _chatFeatureOwner?.OpenAutoModWord(string.IsNullOrWhiteSpace(selectedText)
                ? Message.Content!
                : selectedText);
    }

    internal void RefreshAutoModActions()
    {
        OnPropertyChanged(nameof(HasAutoModLink));
        OnPropertyChanged(nameof(CanAddAutoModWord));
        OnPropertyChanged(nameof(HasMessageAdminActions));
    }

    internal void RefreshModerationState()
    {
        foreach (var property in new[]
                 {
                     nameof(CanEdit), nameof(CanDelete), nameof(CanReply), nameof(CanReact), nameof(CanManagePin),
                     nameof(HasAutoModLink),
                     nameof(CanAddAutoModWord)
                 })
            OnPropertyChanged(property);
        NotifyMessageMenuActions();
        BeginEditCommand.NotifyCanExecuteChanged();
        SaveEditCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        PinCommand.NotifyCanExecuteChanged();
        ReplyCommand.NotifyCanExecuteChanged();
        NotifyReactionCommands();
        RetrySendCommand.NotifyCanExecuteChanged();
        PollCard?.RefreshPermissions();
    }

    private void NotifyMessageMenuActions()
    {
        foreach (var property in new[]
                 {
                     nameof(IsModeratorDelete), nameof(CanDeleteOwnMessage), nameof(CanDeleteAsModerator),
                     nameof(HasMessageContextAdminActions), nameof(HasMessageAdminActions)
                 })
            OnPropertyChanged(property);
    }
}
