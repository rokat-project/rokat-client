using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Views.Administration;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Moves keyboard focus into participant actions and restores the workspace after dismissal.</summary>
public sealed partial class MainWindow
{
    private Control? _contextAdministrationOpener;
    private INotifyPropertyChanged? _contextAdministrationModel;

    private void UpdateContextAdministrationFocus()
    {
        if (_contextAdministrationModel is not null)
            _contextAdministrationModel.PropertyChanged -= OnContextAdministrationPresentationChanged;
        _contextAdministrationModel = _viewModel?.AdministrationTarget as INotifyPropertyChanged;
        if (_contextAdministrationModel is not null)
            _contextAdministrationModel.PropertyChanged += OnContextAdministrationPresentationChanged;

        if (_viewModel?.IsContextAdminOpen == true)
        {
            _contextAdministrationOpener = CanRestoreFocus(_contextAdministrationOpener)
                ? _contextAdministrationOpener
                : FocusManager.GetFocusedElement() as Control;
            FocusContextAdministration(true);
            return;
        }

        var opener = _contextAdministrationOpener;
        _contextAdministrationOpener = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsActive || _viewModel?.IsContextAdminOpen == true) return;
            var target = CanRestoreFocus(opener) ? opener : null;
            if (target is null && _viewModel is { IsAdministrationOpen: true, Administration.ShowParticipants: true })
                target = this.GetVisualDescendants().OfType<AdministrationParticipantsView>()
                    .Select(view => view.SearchField).FirstOrDefault(CanRestoreFocus);
            target ??= WorkspaceGrid.GetVisualDescendants().OfType<Control>().FirstOrDefault(CanRestoreFocus);
            target?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnContextAdministrationPresentationChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ViewModels.Administration.AdminUserViewModel.IsBanConfirmationVisible):
                FocusContextAdministration(true);
                break;
            case nameof(ViewModels.Administration.AdminUserViewModel.IsBusy):
            case nameof(ViewModels.Administration.MemberModerationViewModel.Busy):
                FocusContextAdministration(false);
                break;
        }
    }

    private void FocusContextAdministration(bool force)
    {
        var target = _viewModel?.AdministrationTarget;
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.IsContextAdminOpen != true ||
                !ReferenceEquals(target, _viewModel.AdministrationTarget)) return;
            if (!force && ContextAdministrationPanel.IsKeyboardFocusWithin &&
                FocusManager.GetFocusedElement() is Control focused &&
                !ReferenceEquals(focused, ContextAdministrationPanel) && CanRestoreFocus(focused)) return;
            var controls = ContextAdministrationPanel.GetVisualDescendants().OfType<Control>()
                .Where(CanRestoreFocus).ToArray();
            var cancel = controls.OfType<Button>()
                .FirstOrDefault(button => button.Classes.Contains("adminCancelAction"));
            (cancel ?? controls.FirstOrDefault() ?? ContextAdministrationPanel).Focus();
        });
    }
}
