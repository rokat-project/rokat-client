using Avalonia.Controls;
using Avalonia.Input;

namespace Rokat.Desktop.Views.Voice;

/// <summary>Presents temporary room creation with keyboard focus and protects an in-flight submission from dismissal.</summary>
public sealed partial class TemporaryRoomCreateWindow : Window
{
    private bool _dismissed;

    public TemporaryRoomCreateWindow()
    {
        InitializeComponent();
    }

    public TemporaryRoomCreateWindow(ViewModels.Shell.TemporaryRoomCreateViewModel model) : this()
    {
        DataContext = model;
        Opened += (_, _) =>
        {
            RoomNameInput.Focus(NavigationMethod.Tab);
            RoomNameInput.SelectAll();
        };
        Closing += (_, args) => args.Cancel = !_dismissed && model.IsCreating &&
                                              args.CloseReason is WindowCloseReason.WindowClosing
                                                  or WindowCloseReason.Undefined;
    }

    public void Dismiss()
    {
        _dismissed = true;
        Close();
    }
}
