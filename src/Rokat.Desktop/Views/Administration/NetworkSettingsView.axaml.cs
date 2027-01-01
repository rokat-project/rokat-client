using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using System.ComponentModel;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Shows owner-only Rokat Network settings and confirmation.</summary>
public sealed partial class NetworkSettingsView : UserControl
{
    private NetworkSettingsViewModel? _observed;
    public NetworkSettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnKeyDown;
    }

    private void OnDataContextChanged(object? sender, EventArgs args)
    {
        if (_observed is not null) _observed.PropertyChanged -= OnModelPropertyChanged;
        _observed = DataContext as NetworkSettingsViewModel;
        if (_observed is not null) _observed.PropertyChanged += OnModelPropertyChanged;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not NetworkSettingsViewModel model) return;
        if (args.PropertyName == nameof(NetworkSettingsViewModel.IsQuotaEditing))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_observed, model) || model.IsConfirmationVisible) return;
                Control target = model.IsQuotaEditing ? NetworkQuotaInput : EditQuotaButton;
                target.Focus();
                target.BringIntoView();
            }, DispatcherPriority.Loaded);
            return;
        }
        if (args.PropertyName != nameof(NetworkSettingsViewModel.IsConfirmationVisible)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_observed, model)) return;
            if (model.IsConfirmationVisible) CancelConfirmationButton.Focus();
            else SaveButton.Focus();
        });
    }

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { IsConfirmationVisible: true } model) return;
        switch (args)
        {
            case { Key: Key.Escape } when !model.IsSaving:
                model.CancelConfirmationCommand.Execute(null);
                args.Handled = true;
                return;
            case { Key: Key.Tab }:
                break;
            default:
                return;
        }

        var controls = new[] { CancelConfirmationButton, ConfirmNetworkButton, RetryConflictRefreshButton,
                CloseConfirmationButton }
            .Where(control => control.IsVisible && control.IsEffectivelyEnabled).ToArray();
        if (controls.Length == 0) return;
        var index = Array.FindIndex(controls, control => ReferenceEquals(control, args.Source));
        if (index < 0) index = args.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0 : -1;
        var next = (index + (args.KeyModifiers.HasFlag(KeyModifiers.Shift) ? controls.Length - 1 : 1)) % controls.Length;
        controls[next].Focus();
        args.Handled = true;
    }
}
