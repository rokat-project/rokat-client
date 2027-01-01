using Avalonia.Threading;

namespace Rokat.Desktop.ViewModels.Shell;

public sealed partial class MainWindowViewModel
{
    public UpdateSettingsViewModel? Updates { get; private set; }

    internal void ConfigureUpdates(UpdateSettingsViewModel updates, Action exit)
    {
        Updates = updates;
        updates.HasActivity = HasUpdateBlockingActivity;
        updates.ConfirmExitForUpdate = ConfirmExitAsync;
        updates.ExitForUpdate = () => Dispatcher.UIThread.Post(exit);
        RefreshUpdateNotices();
        OnPropertyChanged(nameof(Updates));
    }

    private bool HasUpdateBlockingActivity() =>
        Voice is { HasVoice: true } or { Busy: true } or { Video.Busy: true } ||
        DirectMessages?.HasCall == true || _directMessageService?.Call is not null ||
        _directMessageService?.HasActiveFile == true ||
        _chats.Values.Any(chat => chat.HasRunningTransfers);

    private void RefreshUpdateNotices()
    {
        var active = ActiveContext;
        // Selection changes before the previous administration client is detached.
        var canOpenPanel = active is not null && ReferenceEquals(active, _adminSession?.Owner) &&
            active.Context.UserId == _adminSession?.ProfileId && HasAdministrationWorkspaceAccess;
        Updates?.SelectServer(active?.Context, ShellPreferences, canOpenPanel);
    }
}
