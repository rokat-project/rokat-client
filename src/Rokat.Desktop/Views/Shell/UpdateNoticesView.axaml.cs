using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Shows update actions from the title bar without resizing the conversation.</summary>
public sealed partial class UpdateNoticesView : UserControl
{
    public UpdateNoticesView()
    {
        InitializeComponent();
        var menu = UpdateIndicator.ContextMenu!;
        var flyout = (Flyout)UpdateIndicator.Flyout!;
        flyout.Opened += (_, _) =>
        {
            UpdateIndicator.Classes.Add("current");
        };
        flyout.Closed += (_, _) =>
        {
            UpdateIndicator.Classes.Remove("current");
        };
        menu.Opening += (_, args) =>
            args.Cancel = DataContext is not (UpdateSettingsViewModel { CanHideClient: true } or
                UpdateSettingsViewModel { ShowServerNotice: true });
        PropertyChanged += (_, change) =>
        {
            if (change.Property != IsVisibleProperty || IsVisible) return;
            var wasOpen = menu.IsOpen || flyout.IsOpen || UpdateIndicator.IsFocused;
            if (menu.IsOpen) menu.Close();
            if (flyout.IsOpen) UiPopupMotion.HideImmediately(flyout);
            if (wasOpen) Dispatcher.UIThread.Post(RestoreFocus);
        };
    }

    private void RestoreFocus()
    {
        if (!IsVisible && TopLevel.GetTopLevel(this)?.FocusManager is { } manager &&
            manager.GetFocusedElement() is null)
            manager.TryMoveFocus(NavigationDirection.Next, new FindNextElementOptions { FocusedElement = UpdateIndicator });
    }
}
