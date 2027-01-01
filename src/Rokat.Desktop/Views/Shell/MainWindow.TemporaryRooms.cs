using System.ComponentModel;
using Avalonia.Input;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Shell;
using Serilog;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Owns the temporary room dialog and restores focus to the server menu button after dismissal.</summary>
public sealed partial class MainWindow
{
    private Voice.TemporaryRoomCreateWindow? _temporaryRoomWindow;

    private async Task UpdateTemporaryRoomWindowAsync()
    {
        if (_viewModel is not { IsTemporaryRoomFormOpen: true, TemporaryRoomCreateForm: { } form } model)
        {
            CloseTemporaryRoomWindow();
            return;
        }

        if (!IsVisible || _temporaryRoomWindow is not null) return;
        Voice.TemporaryRoomCreateWindow? dialog = null;
        try
        {
            dialog = new Voice.TemporaryRoomCreateWindow(form);
            _temporaryRoomWindow = dialog;
            using var cover = ModalBackground.CoverWindow(this);
            await dialog.ShowDialog(this);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Log.Logger.WriteSafeFailure(error, "ShowTemporaryRoomDialog");
            dialog?.Dismiss();
        }
        finally
        {
            if (ReferenceEquals(_temporaryRoomWindow, dialog)) _temporaryRoomWindow = null;
            model.CloseTemporaryRoomForm(form);
            Dispatcher.UIThread.Post(() =>
            {
                var menuButton = ChannelServerHeader.MenuButton;
                if (IsActive && ReferenceEquals(_viewModel, model) && !model.IsTemporaryRoomFormOpen &&
                    CanRestoreFocus(menuButton)) menuButton.Focus(NavigationMethod.Tab);
            });
        }
    }

    private void CloseTemporaryRoomWindow()
    {
        _temporaryRoomWindow?.Dismiss();
    }
}
